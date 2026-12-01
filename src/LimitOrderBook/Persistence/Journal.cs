using System.Buffers.Binary;

namespace LimitOrderBook.Persistence;

/// <summary>
/// How hard the journal tries to make each command durable before the book
/// acts on it. Every step up costs throughput; see the README for numbers.
/// </summary>
/// <param name="FlushEveryRecords">
/// Hand buffered records to the operating system after this many. 1 means
/// every command reaches the OS before it is applied, so a process crash
/// loses nothing. Larger values batch the write system calls.
/// </param>
/// <param name="Fsync">
/// Also ask the OS to put flushed data on disk (fsync), so a power loss
/// loses at most the unflushed batch.
/// </param>
public sealed record JournalOptions(int FlushEveryRecords = 1, bool Fsync = false)
{
    /// <summary>Batches of 1,000 commands, no fsync: fastest; a crash loses the last unflushed batch.</summary>
    public static JournalOptions Buffered { get; } = new(1_000, false);

    /// <summary>Every command reaches the OS before it is applied: survives a process crash.</summary>
    public static JournalOptions ProcessCrashSafe { get; } = new(1, false);

    /// <summary>Group commit: fsync every 1,000 commands.</summary>
    public static JournalOptions GroupCommit { get; } = new(1_000, true);

    /// <summary>fsync every command: survives power loss, slowest.</summary>
    public static JournalOptions EveryCommandSynced { get; } = new(1, true);
}

/// <summary>
/// Binary encoding of journal records.
///
/// File:   "LOBJ" | u32 version | record*
/// Record: u32 payloadLength | u32 crc32(payload) | payload
/// Payload: u64 sequence | u8 kind | fields (little-endian)
///
/// Each record carries the book sequence number it produces, so a replay can
/// detect gaps, and a CRC, so a record torn by a crash mid-write is detected
/// and discarded instead of being applied.
/// </summary>
internal static class JournalCodec
{
    public const uint Magic = 0x4A424F4C; // "LOBJ" little-endian
    public const uint Version = 1;
    public const int FileHeaderSize = 8;
    public const int RecordHeaderSize = 8;
    public const int MaxPayload = 9 + 52;

    public static int Encode(Span<byte> dest, long sequence, in Op op)
    {
        var p = dest[RecordHeaderSize..];
        BinaryPrimitives.WriteInt64LittleEndian(p, sequence);
        p[8] = (byte)op.Kind;
        int len = 9;
        switch (op.Kind)
        {
            case OpKind.Place:
                var o = op.Order;
                BinaryPrimitives.WriteInt64LittleEndian(p[9..], o.OrderId);
                BinaryPrimitives.WriteInt64LittleEndian(p[17..], o.TraderId);
                p[25] = (byte)o.Side;
                p[26] = (byte)o.Type;
                p[27] = (byte)o.TimeInForce;
                p[28] = o.PostOnly ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteInt64LittleEndian(p[29..], o.Price);
                BinaryPrimitives.WriteInt64LittleEndian(p[37..], o.Quantity);
                BinaryPrimitives.WriteInt64LittleEndian(p[45..], o.StopPrice);
                BinaryPrimitives.WriteInt64LittleEndian(p[53..], o.DisplayQuantity);
                len = 61;
                break;
            case OpKind.Cancel:
                BinaryPrimitives.WriteInt64LittleEndian(p[9..], op.OrderId);
                len = 17;
                break;
            case OpKind.Amend:
                BinaryPrimitives.WriteInt64LittleEndian(p[9..], op.OrderId);
                BinaryPrimitives.WriteInt64LittleEndian(p[17..], op.Order.Price);
                BinaryPrimitives.WriteInt64LittleEndian(p[25..], op.Order.Quantity);
                len = 33;
                break;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(dest, (uint)len);
        BinaryPrimitives.WriteUInt32LittleEndian(dest[4..], Crc32.Compute(p[..len]));
        return RecordHeaderSize + len;
    }

    public static bool TryDecode(ReadOnlySpan<byte> p, out long sequence, out Op op)
    {
        sequence = 0;
        op = default;
        if (p.Length < 9)
        {
            return false;
        }
        sequence = BinaryPrimitives.ReadInt64LittleEndian(p);
        var kind = (OpKind)p[8];
        switch (kind)
        {
            case OpKind.Place when p.Length == 61:
                op = Op.Place(new OrderRequest(
                    OrderId: BinaryPrimitives.ReadInt64LittleEndian(p[9..]),
                    TraderId: BinaryPrimitives.ReadInt64LittleEndian(p[17..]),
                    Side: (Side)p[25],
                    Type: (OrderType)p[26],
                    Price: BinaryPrimitives.ReadInt64LittleEndian(p[29..]),
                    Quantity: BinaryPrimitives.ReadInt64LittleEndian(p[37..]),
                    TimeInForce: (TimeInForce)p[27],
                    StopPrice: BinaryPrimitives.ReadInt64LittleEndian(p[45..]),
                    DisplayQuantity: BinaryPrimitives.ReadInt64LittleEndian(p[53..]),
                    PostOnly: p[28] != 0));
                return true;
            case OpKind.Cancel when p.Length == 17:
                op = Op.Cancel(BinaryPrimitives.ReadInt64LittleEndian(p[9..]));
                return true;
            case OpKind.Amend when p.Length == 33:
                op = Op.Amend(BinaryPrimitives.ReadInt64LittleEndian(p[9..]),
                    BinaryPrimitives.ReadInt64LittleEndian(p[17..]),
                    BinaryPrimitives.ReadInt64LittleEndian(p[25..]));
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// Appends commands to the journal. Write-ahead: the caller appends a
/// command before applying it to the book.
/// </summary>
public sealed class JournalWriter : IDisposable
{
    private readonly FileStream _file;
    private readonly JournalOptions _options;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _buffered;
    private int _unflushedRecords;

    /// <summary>Opens (creating if needed) a journal and appends at its end.</summary>
    public JournalWriter(string path, JournalOptions? options = null)
    {
        _options = options ?? JournalOptions.ProcessCrashSafe;
        _file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        if (_file.Length == 0)
        {
            Span<byte> header = stackalloc byte[JournalCodec.FileHeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(header, JournalCodec.Magic);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], JournalCodec.Version);
            _file.Write(header);
        }
        _file.Seek(0, SeekOrigin.End);
    }

    public void Append(long sequence, in Op op)
    {
        if (_buffer.Length - _buffered < JournalCodec.RecordHeaderSize + JournalCodec.MaxPayload)
        {
            WriteBuffer();
        }
        _buffered += JournalCodec.Encode(_buffer.AsSpan(_buffered), sequence, op);
        if (++_unflushedRecords >= _options.FlushEveryRecords)
        {
            Commit();
        }
    }

    /// <summary>Bytes in the journal file, including records not yet handed to the OS.</summary>
    public long Length => _file.Length + _buffered;

    /// <summary>Hands all buffered records to the OS and fsyncs, whatever the options say.</summary>
    public void Sync()
    {
        WriteBuffer();
        _file.Flush(flushToDisk: true);
        _unflushedRecords = 0;
    }

    /// <summary>Hands all buffered records to the OS, and fsyncs if the options say so.</summary>
    public void Commit()
    {
        WriteBuffer();
        if (_options.Fsync && _unflushedRecords > 0)
        {
            _file.Flush(flushToDisk: true);
        }
        _unflushedRecords = 0;
    }

    private void WriteBuffer()
    {
        if (_buffered > 0)
        {
            _file.Write(_buffer, 0, _buffered);
            _buffered = 0;
        }
    }

    public void Dispose()
    {
        Commit();
        _file.Dispose();
    }
}

/// <summary>What a journal read found.</summary>
/// <param name="ValidLength">Bytes up to the end of the last intact record.</param>
/// <param name="DiscardedBytes">Bytes after it: a torn or corrupted tail.</param>
public sealed record JournalScan(long Records, long FirstSequence, long LastSequence, long ValidLength, long DiscardedBytes,
    string? DiscardReason);

public static class JournalReader
{
    /// <summary>
    /// Reads every intact record. Stops at the first record that is
    /// incomplete, fails its CRC, does not decode, or breaks the sequence:
    /// after a crash only the tail can be torn, so everything after the first
    /// bad record is treated as lost. Records are streamed to onRecord, so a
    /// journal of any size is read in constant memory.
    /// </summary>
    /// <param name="startOffset">Byte offset of the first record to read (a record boundary).</param>
    public static JournalScan Read(string path, Action<long, Op>? onRecord = null, long startOffset = JournalCodec.FileHeaderSize)
    {
        long count = 0, first = 0;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1 << 16);
        long length = file.Length;
        Span<byte> header = stackalloc byte[JournalCodec.FileHeaderSize];
        if (length < JournalCodec.FileHeaderSize)
        {
            return new JournalScan(0, 0, 0, 0, length, length == 0 ? null : "incomplete file header");
        }
        file.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != JournalCodec.Magic ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != JournalCodec.Version)
        {
            throw new InvalidDataException($"{path} is not a version {JournalCodec.Version} order book journal");
        }

        if (startOffset > length)
        {
            throw new InvalidDataException(
                $"journal is {length} bytes but should reach at least {startOffset}: committed records were lost");
        }
        file.Seek(startOffset, SeekOrigin.Begin);
        long valid = startOffset;
        long previous = -1;
        Span<byte> recordHeader = stackalloc byte[JournalCodec.RecordHeaderSize];
        Span<byte> payload = stackalloc byte[JournalCodec.MaxPayload];
        string? reason = null;
        while (valid < length)
        {
            if (length - valid < JournalCodec.RecordHeaderSize)
            {
                reason = "incomplete record header";
                break;
            }
            file.ReadExactly(recordHeader);
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(recordHeader);
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(recordHeader[4..]);
            if (len < 9 || len > JournalCodec.MaxPayload)
            {
                reason = $"bad record length {len}";
                break;
            }
            if (length - valid - JournalCodec.RecordHeaderSize < len)
            {
                reason = "incomplete record";
                break;
            }
            var p = payload[..len];
            file.ReadExactly(p);
            if (Crc32.Compute(p) != crc)
            {
                reason = "checksum mismatch";
                break;
            }
            if (!JournalCodec.TryDecode(p, out long seq, out var op))
            {
                reason = "undecodable record";
                break;
            }
            if (previous >= 0 && seq != previous + 1)
            {
                reason = $"sequence gap: {previous} then {seq}";
                break;
            }
            onRecord?.Invoke(seq, op);
            if (count++ == 0)
            {
                first = seq;
            }
            previous = seq;
            valid += JournalCodec.RecordHeaderSize + len;
        }
        return new JournalScan(count, first, count == 0 ? 0 : previous, valid, length - valid, reason);
    }
}
