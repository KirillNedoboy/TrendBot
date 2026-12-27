using System.Text;
using System.Text.Json;

namespace TradingBot.App;

/// <summary>Logical application quotas. These do not bound CLR, filesystem allocation, or wire bytes.</summary>
internal sealed class SignalOkxS1ResourceBounds
{
    internal const int MaximumFrameBytes = 64 * 1024;
    internal const int MaximumRows = 128;
    private const int MaximumRowBytes = 4 * 1024;
    private const int MaximumShutdownMilliseconds = 2_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static SignalOkxS1ResourceBounds Smoke { get; } = new();

    internal SignalOkxS1ResourceBounds(
        int frameBytes = MaximumFrameBytes,
        int fragmentBytes = MaximumFrameBytes,
        int fragmentsPerMessage = 128,
        int messages = 128,
        int rowsPerBatch = MaximumRows,
        int totalRows = MaximumRows,
        long inputBytes = SignalOkxOfflineAdmission.SessionCapBytes,
        long serializedBytes = SignalOkxOfflineAdmission.SessionCapBytes - SignalOkxCaptureReceipt.MaxMarkerBytes,
        long outputBytes = SignalOkxOfflineAdmission.SessionCapBytes,
        int markerBytes = SignalOkxCaptureReceipt.MaxMarkerBytes,
        int rowBytes = MaximumRowBytes,
        int jsonDepth = 16,
        int sessionMilliseconds = SignalOkxOfflineAdmission.DeadlineMs,
        int ackMilliseconds = SignalOkxOfflineAdmission.AckDeadlineMs,
        int shutdownMilliseconds = MaximumShutdownMilliseconds)
    {
        FrameBytes = Require(frameBytes, MaximumFrameBytes, nameof(frameBytes));
        FragmentBytes = Require(fragmentBytes, FrameBytes, nameof(fragmentBytes));
        FragmentsPerMessage = Require(fragmentsPerMessage, 128, nameof(fragmentsPerMessage));
        Messages = Require(messages, 128, nameof(messages));
        TotalRows = Require(totalRows, MaximumRows, nameof(totalRows));
        RowsPerBatch = Require(rowsPerBatch, TotalRows, nameof(rowsPerBatch));
        InputBytes = Require(inputBytes, SignalOkxOfflineAdmission.SessionCapBytes, nameof(inputBytes));
        SerializedBytes = Require(serializedBytes, SignalOkxOfflineAdmission.SessionCapBytes, nameof(serializedBytes));
        OutputBytes = Require(outputBytes, SignalOkxOfflineAdmission.SessionCapBytes, nameof(outputBytes));
        MarkerBytes = Require(markerBytes, (int)Math.Min(OutputBytes - 1, SignalOkxCaptureReceipt.MaxMarkerBytes), nameof(markerBytes));
        RowBytes = Require(rowBytes, (int)Math.Min(SerializedBytes, MaximumRowBytes), nameof(rowBytes));
        JsonDepth = Require(jsonDepth, 16, nameof(jsonDepth));
        SessionMilliseconds = Require(sessionMilliseconds, SignalOkxOfflineAdmission.DeadlineMs, nameof(sessionMilliseconds));
        AckMilliseconds = Require(ackMilliseconds, Math.Min(SessionMilliseconds, SignalOkxOfflineAdmission.AckDeadlineMs), nameof(ackMilliseconds));
        ShutdownMilliseconds = Require(shutdownMilliseconds, MaximumShutdownMilliseconds, nameof(shutdownMilliseconds));
    }

    internal int FrameBytes { get; }
    internal int FragmentBytes { get; }
    internal int FragmentsPerMessage { get; }
    internal int Messages { get; }
    internal int RowsPerBatch { get; }
    internal int TotalRows { get; }
    internal long InputBytes { get; }
    internal long SerializedBytes { get; }
    internal long GzipBytes => OutputBytes - MarkerBytes;
    internal int MarkerBytes { get; }
    internal long OutputBytes { get; }
    internal int RowBytes { get; }
    internal int JsonDepth { get; }
    internal int SessionMilliseconds { get; }
    internal int AckMilliseconds { get; }
    internal int ShutdownMilliseconds { get; }
    internal const int ConnectAttempts = 1;
    internal const int SubscriptionAttempts = 1;

    internal int ReadCapacity(int assembled, long received)
    {
        if (!CanConsume(assembled, 0, FrameBytes) || !CanConsume(received, 0, InputBytes))
        {
            return 0;
        }

        return (int)Math.Min(FragmentBytes, Math.Min(FrameBytes - assembled, InputBytes - received));
    }

    internal static bool CanConsume(long used, long count, long limit) =>
        used >= 0 && count >= 0 && limit >= used && count <= limit - used;

    internal bool TryEncodeMarker(string text, long compressedBytes, out byte[] bytes)
    {
        bytes = [];
        if (text.Length > MarkerBytes || !CanConsume(compressedBytes, 0, GzipBytes))
        {
            return false;
        }

        try
        {
            int count = Utf8.GetByteCount(text);
            if (count == 0 || count > MarkerBytes || !CanConsume(compressedBytes, count, OutputBytes))
            {
                return false;
            }

            bytes = Utf8.GetBytes(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    internal RowBuffer CreateRowBuffer() => new(RowBytes, SerializedBytes);

    private static int Require(int value, int cap, string name) =>
        value > 0 && value <= cap ? value : throw new ArgumentOutOfRangeException(name);

    private static long Require(long value, long cap, string name) =>
        value > 0 && value <= cap ? value : throw new ArgumentOutOfRangeException(name);

    /// <summary>Fixed staging buffer. A rejected row never reaches the gzip writer.</summary>
    internal sealed class RowBuffer(int capacity, long totalLimit) : Stream
    {
        private readonly byte[] _bytes = new byte[capacity];
        private int _limit;
        private int _count;
        internal int PeakBytes { get; private set; }

        internal int WriteRow<T>(T row, JsonSerializerOptions options, Stream gzip, long alreadySerialized)
        {
            if (!CanConsume(alreadySerialized, 1, totalLimit))
            {
                return -1;
            }

            _count = 0;
            _limit = (int)Math.Min(_bytes.Length - 1, totalLimit - alreadySerialized - 1);
            try
            {
                JsonSerializer.Serialize(this, row, options);
            }
            catch (RowQuotaException)
            {
                return -1;
            }

            _bytes[_count++] = (byte)'\n';
            PeakBytes = Math.Max(PeakBytes, _count);
            gzip.Write(_bytes.AsSpan(0, _count));
            return _count;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _count;
        public override long Position { get => _count; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > _limit - _count)
            {
                throw new RowQuotaException();
            }

            buffer.CopyTo(_bytes.AsSpan(_count));
            _count += buffer.Length;
            PeakBytes = Math.Max(PeakBytes, _count);
        }

        private sealed class RowQuotaException : IOException;
    }
}

