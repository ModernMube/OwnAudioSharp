using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ownaudio.Core.Common;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CS0618 // the type is obsolete, testing it is the whole point of this file

namespace Ownaudio.EngineTest
{
    /// <summary>
    /// Test suite for LockFreeRingBuffer.
    /// Tests thread-safe operations, capacity management, and concurrent access.
    /// The engine buffers natively now, so this is API contract coverage until 5.0 drops the type.
    /// </summary>
    [TestClass]
    public class RingBufferTests
    {
        [TestMethod]
        public void ConcurrentWriteRead_ShouldBeThreadSafe()
        {
            // Arrange
            var buffer = new LockFreeRingBuffer<float>(8192);
            int itemsToProcess = 10000;
            int itemsWritten = 0;
            int itemsRead = 0;
            bool writeComplete = false;

            // Act
            var writeTask = Task.Run(() =>
            {
                for (int i = 0; i < itemsToProcess; i++)
                {
                    float[] data = { i };
                    while (buffer.Write(data) == 0)
                    {
                        Thread.Sleep(1);
                    }
                    Interlocked.Increment(ref itemsWritten);
                }
                writeComplete = true;
            });

            var readTask = Task.Run(() =>
            {
                while (!writeComplete || buffer.Available > 0)
                {
                    float[] data = new float[1];
                    int read = buffer.Read(data);
                    if (read > 0)
                    {
                        Interlocked.Increment(ref itemsRead);
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                }
            });

            Task.WaitAll(writeTask, readTask);

            // Assert
            Assert.AreEqual(itemsToProcess, itemsWritten, "All items should be written");
            Assert.AreEqual(itemsToProcess, itemsRead, "All items should be read");
            Assert.AreEqual(0, buffer.Available, "Buffer should be empty at the end");
        }

        [TestMethod]
        public void LargeDataTransfer_ShouldSucceed()
        {
            // Arrange
            var buffer = new LockFreeRingBuffer<float>(8192);
            int totalSamples = 100000;
            float[] writeData = Enumerable.Range(0, totalSamples).Select(x => (float)x).ToArray();
            float[] readData = new float[totalSamples];

            int writePos = 0;
            int readPos = 0;

            // Act - Write and read in chunks
            while (writePos < totalSamples || readPos < writePos)
            {
                // Write chunk
                if (writePos < totalSamples)
                {
                    int chunkSize = Math.Min(512, totalSamples - writePos);
                    int written = buffer.Write(writeData.AsSpan(writePos, chunkSize));
                    writePos += written;
                }

                // Read chunk
                if (readPos < writePos)
                {
                    int toRead = Math.Min(512, totalSamples - readPos);
                    int read = buffer.Read(readData.AsSpan(readPos, toRead));
                    readPos += read;
                }
            }

            // Assert
            Assert.AreEqual(totalSamples, readPos, "Should read all samples");
            CollectionAssert.AreEqual(writeData, readData, "Data should match");
        }

        [TestMethod]
        public void Write_ThatFits_IsNeverTruncated()
        {
            // Sub-frame tails have to go through untouched, otherwise Send() would spin forever on them.
            var buffer = new LockFreeRingBuffer<float>(1024, 12);
            float[] data = new float[5];

            Assert.AreEqual(5, buffer.Write(data), "A write with room to spare goes in as asked");
        }

        [TestMethod]
        public void Overflow_ShouldNotRotateChannels()
        {
            //Regression for the ASIO capture report: a mid-frame drop used to shift every channel
            const int channels = 12;
            var buffer = new LockFreeRingBuffer<float>(64, channels);

            float[] block = new float[channels * 2];
            for (int i = 0; i < block.Length; i++) block[i] = i % channels;

            for (int i = 0; i < 8; i++) buffer.Write(block);

            float[] drained = new float[buffer.Available];
            int read = buffer.Read(drained);

            Assert.AreEqual(0, read % channels, "Drain should come out frame aligned");
            for (int i = 0; i < read; i++)
                Assert.AreEqual(i % channels, drained[i], $"Channel rotated at sample {i}");
        }
    }
}

#pragma warning restore CS0618
