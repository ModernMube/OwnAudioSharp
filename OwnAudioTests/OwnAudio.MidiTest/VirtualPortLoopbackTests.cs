using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OwnAudio.Midi.IO;

namespace OwnAudio.MidiTest;

/// <summary>
/// Sends through a virtual output and reads it back on an input opened by name, the way another
/// app would see our port. WinMM has no virtual ports, so nothing to do on Windows.
/// </summary>
[TestClass]
[OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
public sealed class VirtualPortLoopbackTests
{
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Unique per run, two test runs at once would hear each other otherwise.
    /// </summary>
    private readonly string _name = $"OATest_{Guid.NewGuid():N}";

    [TestMethod]
    public void SysEx_ArrivesWhole()
    {
        byte[] payload = new byte[512];
        for (int i = 1; i < payload.Length - 1; i++) payload[i] = (byte)(i % 128);
        payload[0] = 0xF0;
        payload[^1] = 0xF7;

        using IMidiOutputPort output = MidiPortFactory.CreateVirtualOutput(_name);
        output.Open();
        using IMidiInputPort input = _openOtherEnd();

        var received = new List<byte>();
        using var done = new ManualResetEventSlim();
        input.SysExReceived += data =>
        {
            received.AddRange(data.ToArray());
            if (received[^1] == 0xF7) done.Set();
        };
        input.Start();

        output.SendSysEx(payload);

        Assert.IsTrue(done.Wait(_patience), "The SysEx never came out the other end.");
        CollectionAssert.AreEqual(payload, received);
    }

    [TestMethod]
    public void ShortMessages_ArriveIntactAndInOrder()
    {
        const int count = 10;

        using IMidiOutputPort output = MidiPortFactory.CreateVirtualOutput(_name);
        output.Open();
        using IMidiInputPort input = _openOtherEnd();

        var received = new List<MidiMessage>();
        using var done = new CountdownEvent(count);
        input.MessageReceived += msg =>
        {
            received.Add(msg);
            if (!done.IsSet) done.Signal();
        };
        input.Start();

        for (int i = 0; i < count; i++) output.Send(new MidiMessage(0x93, (byte)(60 + i), 100));

        Assert.IsTrue(done.Wait(_patience), $"Only {received.Count} of {count} messages arrived.");
        for (int i = 0; i < count; i++)
        {
            Assert.AreEqual(0x93, received[i].Status);
            Assert.AreEqual(60 + i, received[i].Data1, $"Message {i} is out of order.");
            Assert.AreEqual(100, received[i].Data2);
        }
    }

    /// <summary>
    /// Opens the input side of our virtual output. ALSA decorates the port name, so we look for
    /// ours inside it, and a fresh port may take a moment to show up.
    /// </summary>
    private IMidiInputPort _openOtherEnd()
    {
        var clock = Stopwatch.StartNew();
        string? _port;
        while ((_port = MidiPortFactory.GetInputPortNames().FirstOrDefault(n => n.Contains(_name))) is null)
        {
            if (clock.Elapsed > _patience) Assert.Fail("The virtual output never showed up among the inputs.");
            Thread.Sleep(20);
        }

        IMidiInputPort input = MidiPortFactory.OpenInput(_port);
        input.Open();
        return input;
    }
}
