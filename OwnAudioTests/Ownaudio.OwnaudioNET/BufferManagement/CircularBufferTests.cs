using OwnaudioNET.BufferManagement;

#pragma warning disable CS0618 // the type is obsolete, testing it is the whole point of this file

namespace Ownaudio.OwnaudioNET.Tests.BufferManagement;

/// <summary>
/// Tests for the CircularBuffer class.
/// The engine buffers natively now, so this is API contract coverage until 5.0 drops the type.
/// </summary>
public class CircularBufferTests
{
    [Fact]
    public void WrapAround_KeepsTheDataInOrder()
    {
        var buffer = new CircularBuffer(100);
        float[] data = Enumerable.Range(0, 130).Select(i => (float)i).ToArray();

        buffer.Write(data.AsSpan(0, 80));
        buffer.Read(new float[50]);
        buffer.Write(data.AsSpan(80)).Should().Be(50);

        var rest = new float[80];
        buffer.Read(rest).Should().Be(80);
        rest.Should().Equal(data[50..]);
    }

    [Fact]
    public void Read_ShortRead_ShouldLeavePartialFrameBehind()
    {
        var buffer = new CircularBuffer(1024, 4);
        buffer.Write(new float[6]);

        int read = buffer.Read(new float[8]);

        read.Should().Be(4);
        buffer.Available.Should().Be(2);
    }

    [Fact]
    public void Write_ThatFits_IsNeverTruncated()
    {
        var buffer = new CircularBuffer(1024, 12);

        buffer.Write(new float[5]).Should().Be(5);
    }

    [Fact]
    public void Overflow_ShouldNotRotateChannels()
    {
        //Same regression as the engine side ring: a mid-frame drop used to shift every channel
        const int channels = 12;
        var buffer = new CircularBuffer(64, channels);

        var block = new float[channels * 2];
        for (int i = 0; i < block.Length; i++) block[i] = i % channels;

        for (int i = 0; i < 8; i++) buffer.Write(block);

        var drained = new float[buffer.Available];
        int read = buffer.Read(drained);

        (read % channels).Should().Be(0);
        for (int i = 0; i < read; i++)
            drained[i].Should().Be(i % channels, $"channel rotated at sample {i}");
    }
}

#pragma warning restore CS0618
