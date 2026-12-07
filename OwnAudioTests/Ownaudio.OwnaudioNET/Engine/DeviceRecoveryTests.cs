using FluentAssertions;
using OwnaudioNET.Engine;
using Xunit;

namespace Ownaudio.OwnaudioNET.Tests.Engine;

/// <summary>
/// What the engine does about a device that went away, played through without one.
/// </summary>
public sealed class DeviceRecoveryTests
{
    private readonly DeviceRecovery _recovery = new DeviceRecovery();

    private void _look(bool back, bool pinned = true, bool fallback = true, bool hasDefault = true)
        => _recovery.Look(back, hasDefault, pinned, fallback);

    [Fact]
    public void NothingLost_NothingToDo()
    {
        _look(back: true);

        _recovery.TakeReopen().Should().BeFalse();
        _recovery.Waiting.Should().BeFalse();
    }

    [Fact]
    public void PinnedDevice_FallsBack_ThenHopsHome()
    {
        _recovery.Lose("USB").Should().BeTrue();
        _recovery.Lose("USB").Should().BeFalse("it is known to be gone by then");
        _recovery.Down.Should().BeTrue();

        _look(back: false);
        _recovery.TakeReopen().Should().BeTrue();
        _recovery.OnFallback.Should().BeTrue();
        _recovery.Reopened(true).Should().BeFalse("the default is not the device we lost");
        _recovery.Down.Should().BeFalse();

        _look(back: false);
        _recovery.TakeReopen().Should().BeFalse("it plays, there is nothing to hop to yet");

        _look(back: true);
        _recovery.TakeReopen().Should().BeTrue();
        _recovery.OnFallback.Should().BeFalse();
        _recovery.Reopened(true).Should().BeTrue();
        _recovery.Waiting.Should().BeFalse();
    }

    [Fact]
    public void WithoutFallback_WaitsForTheSameDevice()
    {
        _recovery.Lose("USB");

        _look(back: false, fallback: false);
        _recovery.TakeReopen().Should().BeFalse();
        _recovery.Down.Should().BeTrue();

        _look(back: true, fallback: false);
        _recovery.TakeReopen().Should().BeTrue();
        _recovery.Reopened(true).Should().BeTrue();
    }

    [Fact]
    public void SystemDefault_JustOpensTheNextDefault()
    {
        _recovery.Lose("Speakers");

        _look(back: false, pinned: false);
        _recovery.TakeReopen().Should().BeTrue();
        _recovery.Reopened(true);

        _recovery.OnFallback.Should().BeFalse();
        _recovery.Waiting.Should().BeFalse("the default is what was asked for, there is nowhere to hop back to");
    }

    [Fact]
    public void NoDeviceLeft_KeepsWaiting()
    {
        _recovery.Lose("USB");

        _look(back: false, hasDefault: false);
        _recovery.TakeReopen().Should().BeFalse();

        _look(back: false);
        _recovery.TakeReopen().Should().BeTrue();
    }

    [Fact]
    public void ListedButDeadDevice_DoesNotKeepUsOffTheFallback()
    {
        _recovery.Lose("USB");

        _look(back: true);
        _recovery.TakeReopen().Should().BeTrue();
        _recovery.Reopened(false);
        _recovery.Down.Should().BeTrue();

        _look(back: true);
        _recovery.TakeReopen().Should().BeTrue();
        _recovery.OnFallback.Should().BeTrue();
        _recovery.Reopened(true);

        _look(back: true);
        _recovery.TakeReopen().Should().BeFalse("it refused once and never left the list");

        _look(back: false);
        _look(back: true);
        _recovery.TakeReopen().Should().BeTrue();
    }

    [Fact]
    public void FallbackLostToo_StillWaitsForTheFirstOne()
    {
        _recovery.Lose("USB");
        _look(back: false);
        _recovery.TakeReopen();
        _recovery.Reopened(true);

        _recovery.Lose("Speakers").Should().BeTrue();

        _recovery.LostDevice.Should().Be("USB");
        _recovery.Down.Should().BeTrue();
    }
}
