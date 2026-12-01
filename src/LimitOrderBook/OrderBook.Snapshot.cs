using LimitOrderBook.Persistence;

namespace LimitOrderBook;

public sealed partial class OrderBook
{
    private const uint SnapshotMagic = 0x53424F4C; // "LOBS"
    private const uint SnapshotVersion = 1;

    /// <summary>
    /// Writes the complete state of the book: every resting order and pending
    /// stop in exact queue order, plus the counters (sequence, next trade ID,
    /// last trade price). Reading it back gives a book that behaves
    /// identically from here on. The output is canonical, so two books in the
    /// same state produce the same bytes. Format: header, orders, then a CRC-32
    /// of everything before it.
    /// </summary>
    public void WriteSnapshot(Stream destination)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(SnapshotMagic);
            w.Write(SnapshotVersion);
            w.Write(_sequence);
            w.Write(_nextTradeId);
            w.Write(_nextSeq);
            w.Write(_lastTradePrice);
            w.Write(_orders.Count);
            foreach (var side in new[] { _bids, _asks, _buyStops, _sellStops })
            {
                foreach (var level in side.BestFirst())
                {
                    for (var o = level.Head; o is not null; o = o.Next)
                    {
                        w.Write(o.Id);
                        w.Write(o.TraderId);
                        w.Write((byte)o.Side);
                        w.Write(o.IsStop);
                        w.Write(o.PostOnly);
                        w.Write(o.Price);
                        w.Write(o.Remaining);
                        w.Write(o.Visible);
                        w.Write(o.Peak);
                        if (o is StopOrder s)
                        {
                            w.Write((byte)s.Type);
                            w.Write((byte)s.TimeInForce);
                            w.Write(s.LimitPrice);
                            w.Write(s.Seq);
                        }
                    }
                }
            }
        }
        var body = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        destination.Write(body);
        Span<byte> crc = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(crc, Crc32.Compute(body));
        destination.Write(crc);
    }

    /// <summary>Restores a book written by WriteSnapshot. Throws InvalidDataException if it is damaged.</summary>
    public static OrderBook ReadSnapshot(Stream source, ITradeListener? listener = null, bool pooling = true)
    {
        using var ms = new MemoryStream();
        source.CopyTo(ms);
        var all = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        if (all.Length < 4 ||
            Crc32.Compute(all[..^4]) != System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(all[^4..]))
        {
            throw new InvalidDataException("snapshot is truncated or corrupted (checksum mismatch)");
        }

        ms.Position = 0;
        using var r = new BinaryReader(ms);
        if (r.ReadUInt32() != SnapshotMagic || r.ReadUInt32() != SnapshotVersion)
        {
            throw new InvalidDataException($"not a version {SnapshotVersion} order book snapshot");
        }
        var book = new OrderBook(listener, pooling)
        {
            _sequence = r.ReadInt64(),
            _nextTradeId = r.ReadInt64(),
            _nextSeq = r.ReadInt64(),
            _lastTradePrice = r.ReadInt64(),
        };
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            long id = r.ReadInt64(), trader = r.ReadInt64();
            var orderSide = (Side)r.ReadByte();
            bool isStop = r.ReadBoolean(), postOnly = r.ReadBoolean();
            var o = isStop ? new StopOrder() : book._pool.RentOrder();
            o.Id = id;
            o.TraderId = trader;
            o.Side = orderSide;
            o.IsStop = isStop;
            o.PostOnly = postOnly;
            o.Price = r.ReadInt64();
            o.Remaining = r.ReadInt64();
            o.Visible = r.ReadInt64();
            o.Peak = r.ReadInt64();
            if (o is StopOrder s)
            {
                s.Type = (OrderType)r.ReadByte();
                s.TimeInForce = (TimeInForce)r.ReadByte();
                s.LimitPrice = r.ReadInt64();
                s.Seq = r.ReadInt64();
            }
            // Orders were written in queue order, so appending restores priority exactly.
            var side = o.IsStop ? book.StopSideOf(o.Side) : book.SideOf(o.Side);
            side.GetOrAdd(o.Price, book._pool).Append(o);
            book._orders.Add(o.Id, o);
            if (o.IsStop)
            {
                book._stopCount++;
            }
        }
        if (ms.Position != ms.Length - 4)
        {
            throw new InvalidDataException("snapshot has unexpected trailing data");
        }
        return book;
    }
}
