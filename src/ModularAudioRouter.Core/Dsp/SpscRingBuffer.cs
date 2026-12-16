namespace ModularAudioRouter.Core.Dsp;

/// <summary>
/// Lock-free Single-Producer Single-Consumer (SPSC) float ring buffer.
/// Safe for one writer thread and one reader thread with zero locks and zero allocations.
/// </summary>
public sealed class SpscRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _mask;
    private long _writePos;
    private long _readPos;
    private long _droppedSamples;

    public int Capacity => _buffer.Length;
    public long DroppedSamples => Volatile.Read(ref _droppedSamples);

    public int AvailableToRead
    {
        get
        {
            long w = Volatile.Read(ref _writePos);
            long r = Volatile.Read(ref _readPos);
            return (int)Math.Clamp(w - r, 0, Capacity);
        }
    }

    public int AvailableToWrite => Capacity - AvailableToRead;

    public SpscRingBuffer(int minimumCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minimumCapacity);
        int size = 1;
        while (size < minimumCapacity)
        {
            size <<= 1;
        }

        _buffer = new float[size];
        _mask = size - 1;
    }

    public int Write(ReadOnlySpan<float> source)
    {
        long w = Volatile.Read(ref _writePos);
        long r = Volatile.Read(ref _readPos);
        int free = Capacity - (int)(w - r);
        int toWrite = Math.Min(source.Length, Math.Max(0, free));

        if (toWrite < source.Length)
        {
            Interlocked.Add(ref _droppedSamples, source.Length - toWrite);
        }

        if (toWrite <= 0)
        {
            return 0;
        }

        int writeIdx = (int)(w & _mask);
        int firstPart = Math.Min(toWrite, Capacity - writeIdx);
        source.Slice(0, firstPart).CopyTo(_buffer.AsSpan(writeIdx, firstPart));

        int secondPart = toWrite - firstPart;
        if (secondPart > 0)
        {
            source.Slice(firstPart, secondPart).CopyTo(_buffer.AsSpan(0, secondPart));
        }

        Volatile.Write(ref _writePos, w + toWrite);
        return toWrite;
    }

    public int Read(Span<float> destination)
    {
        long r = Volatile.Read(ref _readPos);
        long w = Volatile.Read(ref _writePos);
        int available = (int)(w - r);
        int toRead = Math.Min(destination.Length, Math.Max(0, available));

        if (toRead <= 0)
        {
            return 0;
        }

        int readIdx = (int)(r & _mask);
        int firstPart = Math.Min(toRead, Capacity - readIdx);
        _buffer.AsSpan(readIdx, firstPart).CopyTo(destination.Slice(0, firstPart));

        int secondPart = toRead - firstPart;
        if (secondPart > 0)
        {
            _buffer.AsSpan(0, secondPart).CopyTo(destination.Slice(firstPart, secondPart));
        }

        Volatile.Write(ref _readPos, r + toRead);
        return toRead;
    }

    public int Discard(int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        long r = Volatile.Read(ref _readPos);
        long w = Volatile.Read(ref _writePos);
        int available = (int)(w - r);
        int toDiscard = Math.Min(count, Math.Max(0, available));
        if (toDiscard > 0)
        {
            Volatile.Write(ref _readPos, r + toDiscard);
        }
        return toDiscard;
    }

    public void Clear()
    {
        // Advance read position to write position cleanly (consumer-side reset or stopped reset)
        long w = Volatile.Read(ref _writePos);
        Volatile.Write(ref _readPos, w);
        Volatile.Write(ref _droppedSamples, 0);
    }
}
