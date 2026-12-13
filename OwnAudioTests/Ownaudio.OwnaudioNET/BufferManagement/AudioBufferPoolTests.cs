using OwnaudioNET.BufferManagement;

namespace Ownaudio.OwnaudioNET.Tests.BufferManagement;

/// <summary>
/// Tests for the AudioBufferPool class.
/// </summary>
public class AudioBufferPoolTests
{
    [Fact]
    public void Constructor_WithValidParameters_ShouldInitialize()
    {
        // Arrange & Act
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 4, maxPoolSize: 16);

        // Assert
        pool.Should().NotBeNull();
    }

    [Fact]
    public void Rent_ShouldReturnBufferOfCorrectSize()
    {
        // Arrange
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 4, maxPoolSize: 16);

        // Act
        var buffer = pool.Rent();

        // Assert
        buffer.Should().NotBeNull();
        buffer.Length.Should().Be(1024);
    }

    [Fact]
    public void RentAndReturn_ShouldReuseBuffers()
    {
        // Arrange
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 2, maxPoolSize: 8);

        // Act
        var buffer1 = pool.Rent();
        var reference1 = buffer1;
        pool.Return(buffer1);
        var buffer2 = pool.Rent();

        // Assert
        buffer2.Should().BeSameAs(reference1); // Should get the same buffer back
    }

    [Fact]
    public void Return_DropsWhatDoesNotFit()
    {
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 0, maxPoolSize: 16);

        pool.Return(null!);
        pool.Return(new float[512]);

        pool.PoolSize.Should().Be(0, "a wrong sized buffer would come back out of the next Rent");
    }

    [Fact]
    public void RentMultiple_ShouldProvideDistinctBuffers()
    {
        // Arrange
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 4, maxPoolSize: 16);

        // Act
        var buffer1 = pool.Rent();
        var buffer2 = pool.Rent();
        var buffer3 = pool.Rent();

        // Assert
        buffer1.Should().NotBeSameAs(buffer2);
        buffer2.Should().NotBeSameAs(buffer3);
        buffer1.Should().NotBeSameAs(buffer3);
    }

    [Fact]
    public void Clear_ShouldEmptyPool()
    {
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 4, maxPoolSize: 16);
        pool.PoolSize.Should().Be(4);

        pool.Clear();

        pool.PoolSize.Should().Be(0);
    }

    [Fact]
    public void ConcurrentRentAndReturn_ShouldBeSafe()
    {
        // Arrange
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 4, maxPoolSize: 32);
        var tasks = new List<Task>();

        // Act
        for (int i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (int j = 0; j < 100; j++)
                {
                    var buffer = pool.Rent();
                    Thread.Sleep(1);
                    pool.Return(buffer);
                }
            }));
        }

        // Assert
        Action act = () => Task.WaitAll(tasks.ToArray());
        act.Should().NotThrow();
    }

    [Fact]
    public void ExceedMaxPoolSize_ShouldStillWork()
    {
        // Arrange
        var pool = new AudioBufferPool(bufferSize: 1024, initialPoolSize: 2, maxPoolSize: 4);

        // Act - Rent more than max pool size
        var buffers = new List<float[]>();
        for (int i = 0; i < 10; i++)
        {
            buffers.Add(pool.Rent());
        }

        // Return all
        foreach (var buffer in buffers)
        {
            pool.Return(buffer);
        }

        // Assert - Should not throw, just won't keep all in pool
        var newBuffer = pool.Rent();
        newBuffer.Should().NotBeNull();
    }
}
