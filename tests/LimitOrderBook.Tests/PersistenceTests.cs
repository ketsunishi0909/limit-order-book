using LimitOrderBook.Persistence;

namespace LimitOrderBook.Tests;

public sealed class PersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lob-tests-" + Guid.NewGuid().ToString("N"));

    public PersistenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string JournalPath => Path.Combine(_dir, JournaledOrderBook.JournalFile);

    private static Op[] Stream(int n, int seed = 11) => Workload.Generate(n, seed, Workload.Options.FullMix with
    {
        Traders = 8,
        PriceSpread = 4, // narrow, so stops, icebergs and sweeps all happen
    });

    private static byte[] State(OrderBook book)
    {
        using var ms = new MemoryStream();
        book.WriteSnapshot(ms);
        return ms.ToArray();
    }

    private static OrderBook Apply(IEnumerable<Op> ops, ITradeListener? listener = null)
    {
        var book = new OrderBook(listener);
        foreach (var op in ops)
        {
            Workload.Apply(book, op);
        }
        return book;
    }

    private void WriteJournal(Op[] ops, JournalOptions? options = null)
    {
        using var j = JournaledOrderBook.Open(_dir, options: options);
        foreach (var op in ops)
        {
            j.Apply(op);
        }
    }

    /// <summary>Encoded size of each record, to know where record boundaries fall.</summary>
    private static int RecordSize(Op op) => 8 + op.Kind switch { OpKind.Place => 61, OpKind.Cancel => 17, _ => 33 };

    [Fact]
    public void Crc32MatchesTheStandardCheckValue()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));
    }

    [Fact]
    public void JournalRecordsRoundTrip()
    {
        var ops = Stream(3_000).Append(Op.Place(new OrderRequest(long.MaxValue, long.MinValue, Side.Sell,
            OrderType.StopLimit, 7, 8, TimeInForce.FillOrKill, 9, 10, true))).ToArray();
        WriteJournal(ops);

        var read = new List<(long, Op)>();
        var scan = JournalReader.Read(JournalPath, (seq, op) => read.Add((seq, op)));

        Assert.Equal(ops.Length, scan.Records);
        Assert.Equal(0, scan.DiscardedBytes);
        Assert.Equal(ops.Select((op, i) => ((long)i + 1, op)), read);
    }

    [Fact]
    public void ReplayRebuildsTheIdenticalBookAndTrades()
    {
        var ops = Stream(20_000);
        var liveTrades = new TradeLog();
        var live = Apply(ops, liveTrades);
        WriteJournal(ops);

        var replayedTrades = new TradeLog();
        var (recovered, result) = JournaledOrderBook.Recover(_dir, replayedTrades);

        Assert.Equal(ops.Length, result.RecordsReplayed);
        Assert.Equal(State(live), State(recovered));
        Assert.Equal(liveTrades.Trades, replayedTrades.Trades); // same trade IDs: downstream can dedupe
        Assert.Empty(recovered.CheckInvariants());
    }

    /// <summary>
    /// A crash can stop a write at any byte. Wherever the journal is cut,
    /// recovery must rebuild exactly the book of the complete records before
    /// the cut, and the book must then carry on, append after the cut and
    /// recover again to the same state as a book that never crashed.
    /// </summary>
    [Fact]
    public void CrashAtAnyByteRecoversTheLastCompleteCommand()
    {
        var ops = Stream(400);
        WriteJournal(ops);
        byte[] journal = File.ReadAllBytes(JournalPath);
        var expectedFinal = State(Apply(ops));

        var ends = new List<long>(); // byte offset where each record ends
        long pos = 8;
        foreach (var op in ops)
        {
            ends.Add(pos += RecordSize(op));
        }
        Assert.Equal(journal.Length, ends[^1]);

        var rng = new Random(5);
        var cuts = Enumerable.Range(0, 120).Select(_ => (long)rng.Next(journal.Length))
            .Concat(Enumerable.Range(0, 80).Select(i => (long)(journal.Length - i))) // every byte of the last records
            .Append(0L).Append(4L).Append(8L);

        foreach (long cut in cuts)
        {
            File.WriteAllBytes(JournalPath, journal[..(int)cut]);
            int complete = ends.Count(e => e <= cut);

            var (recovered, result) = JournaledOrderBook.Recover(_dir);

            Assert.Equal(complete, result.RecordsReplayed);
            Assert.Equal(State(Apply(ops.Take(complete))), State(recovered));
            long validEnd = cut < 8 ? 0 : complete == 0 ? 8 : ends[complete - 1]; // a partial file header is discarded too
            Assert.Equal(cut - validEnd, result.DiscardedBytes);

            // Resume: reopen, apply the commands that were lost, recover again.
            using (var j = JournaledOrderBook.Open(_dir))
            {
                foreach (var op in ops.Skip(complete))
                {
                    j.Apply(op);
                }
            }
            var (resumed, again) = JournaledOrderBook.Recover(_dir);
            Assert.Equal(0, again.DiscardedBytes);
            Assert.Equal(expectedFinal, State(resumed));
        }
    }

    [Fact]
    public void CorruptedRecordStopsReplayBeforeIt()
    {
        var ops = Stream(300);
        WriteJournal(ops);
        byte[] journal = File.ReadAllBytes(JournalPath);
        long start100 = 8 + ops.Take(100).Sum(op => (long)RecordSize(op)); // record 101 starts here
        journal[start100 + 8 + 12] ^= 0x40; // flip a bit inside its payload
        File.WriteAllBytes(JournalPath, journal);

        var (recovered, result) = JournaledOrderBook.Recover(_dir);

        Assert.Equal(100, result.RecordsReplayed);
        Assert.Equal("checksum mismatch", result.DiscardReason);
        Assert.Equal(start100, new FileInfo(JournalPath).Length); // bad tail cut off
        Assert.Equal(State(Apply(ops.Take(100))), State(recovered));
    }

    /// <summary>
    /// Snapshot at the halfway point, crash, recover from snapshot + journal
    /// tail, then keep trading next to a book that never crashed. Every
    /// later trade must match, which only holds if the snapshot restored
    /// queue priority, iceberg slices, pending stops and the counters exactly.
    /// </summary>
    [Fact]
    public void SnapshotPlusJournalTailBehavesLikeTheBookThatNeverCrashed()
    {
        var ops = Stream(30_000, seed: 21);
        using (var j = JournaledOrderBook.Open(_dir))
        {
            for (int i = 0; i < 20_000; i++)
            {
                j.Apply(ops[i]);
                if (i == 9_999)
                {
                    j.Checkpoint();
                }
            }
        }

        var survivorTrades = new TradeLog();
        var survivor = Apply(ops.Take(20_000), survivorTrades);
        var (recovered, result) = JournaledOrderBook.Recover(_dir);
        Assert.Equal(10_000, result.SnapshotSequence);
        Assert.Equal(10_000, result.RecordsReplayed);
        Assert.Equal(State(survivor), State(recovered));
        Assert.True(recovered.PendingStopCount > 0);

        var recoveredTrades = new TradeLog();
        var continued = OrderBook.ReadSnapshot(new MemoryStream(State(recovered)), recoveredTrades);
        int before = survivorTrades.Trades.Count;
        foreach (var op in ops.Skip(20_000))
        {
            Workload.Apply(survivor, op);
            Workload.Apply(continued, op);
        }
        Assert.True(recoveredTrades.Trades.Count > 1_000);
        Assert.Equal(survivorTrades.Trades.Skip(before), recoveredTrades.Trades);
        Assert.Equal(State(survivor), State(continued));
    }

    [Fact]
    public void DamagedSnapshotIsRejected()
    {
        var bytes = State(Apply(Stream(2_000)));
        bytes[bytes.Length / 2] ^= 1;
        Assert.Throws<InvalidDataException>(() => OrderBook.ReadSnapshot(new MemoryStream(bytes)));
        Assert.Throws<InvalidDataException>(() => OrderBook.ReadSnapshot(new MemoryStream(bytes[..^10])));
    }

    [Fact]
    public void JournalThatEndsBeforeTheSnapshotIsAnError()
    {
        var ops = Stream(1_000);
        using (var j = JournaledOrderBook.Open(_dir))
        {
            foreach (var op in ops)
            {
                j.Apply(op);
            }
            j.Checkpoint();
        }
        var journal = File.ReadAllBytes(JournalPath);
        File.WriteAllBytes(JournalPath, journal[..(journal.Length / 2)]); // lost records the snapshot depends on

        Assert.Throws<InvalidDataException>(() => JournaledOrderBook.Recover(_dir));
    }

    [Fact]
    public void RecoveryFromSnapshotSkipsTheJournalItCovers()
    {
        var ops = Stream(5_000);
        using (var j = JournaledOrderBook.Open(_dir))
        {
            foreach (var op in ops.Take(4_000))
            {
                j.Apply(op);
            }
            j.Checkpoint();
            foreach (var op in ops.Skip(4_000))
            {
                j.Apply(op);
            }
        }
        // Damage a record the snapshot already covers: recovery must not even read it.
        var journal = File.ReadAllBytes(JournalPath);
        journal[8 + 8 + 12] ^= 0xFF;
        File.WriteAllBytes(JournalPath, journal);

        var (recovered, result) = JournaledOrderBook.Recover(_dir);

        Assert.Equal(4_000, result.SnapshotSequence);
        Assert.Equal(1_000, result.RecordsReplayed);
        Assert.Equal(State(Apply(ops)), State(recovered));
    }

    [Fact]
    public void CorruptedSnapshotHeaderIsRejected()
    {
        using (var j = JournaledOrderBook.Open(_dir))
        {
            foreach (var op in Stream(500))
            {
                j.Apply(op);
            }
            j.Checkpoint();
        }
        string path = Path.Combine(_dir, JournaledOrderBook.SnapshotFile);
        var bytes = File.ReadAllBytes(path);
        bytes[2] ^= 1; // inside the stored journal offset
        File.WriteAllBytes(path, bytes);

        Assert.Throws<InvalidDataException>(() => JournaledOrderBook.Recover(_dir));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1_000, false)]
    [InlineData(64, true)]
    public void EveryDurabilityModeWritesTheSameJournal(int flushEvery, bool fsync)
    {
        var ops = Stream(2_000);
        WriteJournal(ops, new JournalOptions(flushEvery, fsync));
        var (recovered, result) = JournaledOrderBook.Recover(_dir);
        Assert.Equal(ops.Length, result.RecordsReplayed);
        Assert.Equal(State(Apply(ops)), State(recovered));
    }
}
