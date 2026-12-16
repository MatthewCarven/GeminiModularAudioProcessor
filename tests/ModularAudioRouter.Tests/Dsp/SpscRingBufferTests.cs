using ModularAudioRouter.Core.Dsp;

namespace ModularAudioRouter.Tests.Dsp;

public sealed class SpscRingBufferTests
{
    [Fact]
    public void WraparoundAndOverflowAccountingWorkCorrectly()
    {
        var rb = new SpscRingBuffer(8); // Capacity = 8
        Assert.Equal(8, rb.Capacity);

        float[] w1 = [1, 2, 3, 4, 5, 6];
        Assert.Equal(6, rb.Write(w1));
        Assert.Equal(6, rb.AvailableToRead);

        float[] r1 = new float[4];
        Assert.Equal(4, rb.Read(r1));
        Assert.Equal([1f, 2f, 3f, 4f], r1);
        Assert.Equal(2, rb.AvailableToRead);

        // Wrap around write of 8 items when only 6 slots free => 2 dropped
        float[] w2 = [7, 8, 9, 10, 11, 12, 13, 14];
        Assert.Equal(6, rb.Write(w2));
        Assert.Equal(2, rb.DroppedSamples);

        float[] r2 = new float[8];
        Assert.Equal(8, rb.Read(r2));
        Assert.Equal([5f, 6f, 7f, 8f, 9f, 10f, 11f, 12f], r2);
    }

    [Fact]
    public async Task ConcurrentProducerConsumerPreservesExactSequence()
    {
        var rb = new SpscRingBuffer(1024);
        const int totalCount = 50_000;

        Task producer = Task.Run(() =>
        {
            float[] chunk = new float[64];
            int sent = 0;
            while (sent < totalCount)
            {
                int n = Math.Min(chunk.Length, totalCount - sent);
                for (int i = 0; i < n; i++)
                {
                    chunk[i] = sent + i;
                }

                int offset = 0;
                while (offset < n)
                {
                    int written = rb.Write(chunk.AsSpan(offset, n - offset));
                    offset += written;
                    if (written == 0) Thread.Yield();
                }
                sent += n;
            }
        });

        Task consumer = Task.Run(() =>
        {
            float[] chunk = new float[73]; // Odd prime size to exercise every wrap alignment
            int received = 0;
            while (received < totalCount)
            {
                int read = rb.Read(chunk);
                if (read == 0)
                {
                    Thread.Yield();
                    continue;
                }

                for (int i = 0; i < read; i++)
                {
                    Assert.Equal((float)(received + i), chunk[i]);
                }
                received += read;
            }
        });

        await Task.WhenAll(producer, consumer);
        Assert.Equal(0, rb.AvailableToRead);
    }
}
