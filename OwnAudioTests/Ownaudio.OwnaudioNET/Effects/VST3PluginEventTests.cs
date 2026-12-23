using System;
using System.Linq;
using FluentAssertions;
using OwnaudioNET.Effects.VST;
using OwnVST3Host;
using Xunit;

namespace Ownaudio.OwnaudioNET.Tests.Effects;

/// <summary>
/// The host casts the package's event type straight to ours, so the two enums have to stay the same.
/// </summary>
public sealed class VST3PluginEventTests
{
    [Fact]
    public void EventTypes_AreTheOnesOfThePackage()
    {
        var _ours = Enum.GetValues<VST3PluginEventType>().Select(t => (t.ToString(), (int)t));
        var _theirs = Enum.GetValues<HostEventType>().Select(t => (t.ToString(), (int)t));

        _ours.Should().Equal(_theirs);
    }
}
