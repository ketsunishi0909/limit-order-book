namespace LimitOrderBook.Persistence;

/// <summary>What recovery found and did.</summary>
/// <param name="SnapshotSequence">Sequence the snapshot was taken at, or 0 without one.</param>
/// <param name="RecordsReplayed">Journal records applied on top of the snapshot.</param>
/// <param name="DiscardedBytes">Torn or corrupted bytes cut from the end of the journal.</param>
public sealed record RecoveryResult(
    long SnapshotSequence,
    long RecordsReplayed,
    long DiscardedBytes,
    string? DiscardReason,
    TimeSpan Elapsed);

/// <summary>
/// An order book that survives crashes. Every command is appended to a
/// write-ahead journal before it is applied, and the matching engine is
/// deterministic, so replaying the journal rebuilds exactly the same book,
/// down to queue positions and trade IDs. Snapshots bound recovery time:
/// recovery loads the latest snapshot and replays only the journal records
/// after it.
///
/// Files in the directory: journal.log (append-only) and snapshot.bin. The
/// snapshot starts with the journal offset it was taken at, so recovery
/// seeks straight to the records after it instead of scanning the journal.
/// </summary>
public sealed class JournaledOrderBook : IDisposable
{
    public const string JournalFile = "journal.log";
    public const string SnapshotFile = "snapshot.bin";

    private readonly string _directory;
    private readonly JournalWriter _journal;

    public OrderBook Book { get; }

    public RecoveryResult Recovery { get; }

    private JournaledOrderBook(string directory, OrderBook book, RecoveryResult recovery, JournalOptions? options)
    {
        _directory = directory;
        Book = book;
        Recovery = recovery;
        _journal = new JournalWriter(Path.Combine(directory, JournalFile), options);
    }

    /// <summary>
    /// Opens the book in a directory, recovering whatever state is there. A
    /// listener passed here also receives the trades re-created by the
    /// replay; trade IDs are deterministic, so a downstream system that keys
    /// on them (as the settlement does) can safely ignore repeats.
    /// </summary>
    public static JournaledOrderBook Open(string directory, ITradeListener? listener = null, JournalOptions? options = null)
    {
        Directory.CreateDirectory(directory);
        var (book, recovery) = Recover(directory, listener);
        return new JournaledOrderBook(directory, book, recovery, options);
    }

    /// <summary>
    /// Rebuilds the book from snapshot.bin (if present) plus journal.log.
    /// A torn tail is cut off the journal so that new records can be
    /// appended after the last intact one.
    /// </summary>
    public static (OrderBook Book, RecoveryResult Result) Recover(string directory, ITradeListener? listener = null)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        string snapshotPath = Path.Combine(directory, SnapshotFile);
        string journalPath = Path.Combine(directory, JournalFile);

        OrderBook book;
        long journalOffset = 8; // just after the journal's file header
        if (File.Exists(snapshotPath))
        {
            using var s = File.OpenRead(snapshotPath);
            Span<byte> head = stackalloc byte[12];
            s.ReadExactly(head);
            if (Crc32.Compute(head[..8]) != System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head[8..]))
            {
                throw new InvalidDataException("snapshot header is corrupted (checksum mismatch)");
            }
            journalOffset = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(head);
            book = OrderBook.ReadSnapshot(s, listener);
        }
        else
        {
            book = new OrderBook(listener);
        }
        long snapshotSeq = book.Sequence;

        if (!File.Exists(journalPath))
        {
            return (book, new RecoveryResult(snapshotSeq, 0, 0, null, System.Diagnostics.Stopwatch.GetElapsedTime(t0)));
        }

        long replayed = 0;
        var scan = JournalReader.Read(journalPath, (seq, op) =>
        {
            if (seq != book.Sequence + 1)
            {
                throw new InvalidDataException(
                    $"journal does not continue the snapshot: book is at {book.Sequence}, next record is {seq}");
            }
            Workload.Apply(book, op);
            replayed++;
        }, startOffset: journalOffset);
        if (scan.DiscardedBytes > 0)
        {
            using var f = new FileStream(journalPath, FileMode.Open, FileAccess.Write);
            f.SetLength(scan.ValidLength);
            f.Flush(flushToDisk: true);
        }
        return (book, new RecoveryResult(snapshotSeq, replayed, scan.DiscardedBytes, scan.DiscardReason,
            System.Diagnostics.Stopwatch.GetElapsedTime(t0)));
    }

    public PlaceResult Place(in OrderRequest request)
    {
        _journal.Append(Book.Sequence + 1, Op.Place(request));
        return Book.Place(request);
    }

    public PlaceResult Amend(long orderId, long newPrice, long newQuantity)
    {
        _journal.Append(Book.Sequence + 1, Op.Amend(orderId, newPrice, newQuantity));
        return Book.Amend(orderId, newPrice, newQuantity);
    }

    public bool Cancel(long orderId)
    {
        _journal.Append(Book.Sequence + 1, Op.Cancel(orderId));
        return Book.Cancel(orderId);
    }

    public void Apply(in Op op)
    {
        switch (op.Kind)
        {
            case OpKind.Place:
                Place(op.Order);
                break;
            case OpKind.Cancel:
                Cancel(op.OrderId);
                break;
            default:
                Amend(op.OrderId, op.Order.Price, op.Order.Quantity);
                break;
        }
    }

    /// <summary>Makes every journaled command as durable as the options allow (group commit point).</summary>
    public void Commit() => _journal.Commit();

    /// <summary>
    /// Writes a snapshot atomically: to a temporary file, fsync, then rename
    /// over the old one. A crash at any point leaves either the old snapshot
    /// or the new one, never a partial file. The journal is fsynced first,
    /// so it always reaches at least as far as the snapshot says it does.
    /// </summary>
    public void Checkpoint()
    {
        _journal.Sync();
        string path = Path.Combine(_directory, SnapshotFile);
        string temp = path + ".tmp";
        using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write))
        {
            Span<byte> head = stackalloc byte[12];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(head, _journal.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(head[8..], Crc32.Compute(head[..8]));
            f.Write(head);
            Book.WriteSnapshot(f);
            f.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public void Dispose() => _journal.Dispose();
}
