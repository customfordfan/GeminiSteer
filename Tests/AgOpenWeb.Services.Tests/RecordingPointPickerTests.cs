// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests;

/// <summary>Which point a new AB line or curve is recorded from (<see cref="RecordingPointPicker"/>): the tractor's
/// pivot as AgOpenGPS does, or the implement's working centre where its own GPS puts it, and never the tractor's in
/// the implement's place.</summary>
[TestFixture]
public class RecordingPointPickerTests
{
    private const long Now = 1_000_000;
    private ImplementGpsView _view = null!;
    private ToolPose _tool;
    private RecordingPointPicker _picker = null!;

    // a good pose: the implement's receiver RTK fixed and paired, 0.5 m right of and 0.2 m ahead of the model, turned 2 degrees
    private static ImplementGpsView Good() => ImplementGpsView.Off with
    {
        Enabled = true, Listening = true, Heard = true, HasPose = true, Paired = true, FixQuality = 4,
        AcrossM = 0.5, AlongM = 0.2, HeadingDiffDeg = 2, SampleMs = Now - 100,
    };

    [SetUp]
    public void SetUp()
    {
        _view = Good();
        _tool = new ToolPose(new Vec3(100, 200, 0), 0, true);
        _picker = new RecordingPointPicker(() => _view, () => Now);
    }

    [Test]
    public void The_tractor_is_the_default_and_gives_the_pivot_as_it_is()
    {
        Assert.That(_picker.Choice, Is.EqualTo(RecordingPoint.Tractor));
        Assert.That(_picker.TryGet(_tool, 1, 2, 3, out var e, out var n, out var h, out var why), Is.True);
        Assert.Multiple(() => { Assert.That(e, Is.EqualTo(1)); Assert.That(n, Is.EqualTo(2)); Assert.That(h, Is.EqualTo(3)); Assert.That(why, Is.Null); });
    }

    [Test]
    public void The_tractor_choice_needs_no_implement_gps_at_all()
    {
        _view = ImplementGpsView.Off;
        Assert.That(_picker.TryGet(_tool, 1, 2, 3, out _, out _, out _, out _), Is.True);
    }

    [Test]
    public void The_implement_choice_gives_its_working_centre_and_its_own_heading()
    {
        _picker.Choice = RecordingPoint.Implement;
        Assert.That(_picker.TryGet(_tool, 0, 0, 0, out var e, out var n, out var h, out _), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(e, Is.EqualTo(100.5).Within(1e-9));
            Assert.That(n, Is.EqualTo(200.2).Within(1e-9));
            Assert.That(h, Is.EqualTo(2).Within(1e-9));
        });
    }

    [TestCaseSource(nameof(WhatCannotBeRecorded))]
    public void The_implement_choice_gives_no_point_and_says_why_when_it_is_not_good_enough(string what, System.Func<ImplementGpsView, ImplementGpsView> spoil)
    {
        _picker.Choice = RecordingPoint.Implement;
        _view = spoil(Good());
        Assert.That(_picker.TryGet(_tool, 7, 8, 9, out var e, out var n, out var h, out var why), Is.False, what);
        Assert.Multiple(() =>
        {
            Assert.That(why, Is.Not.Null.And.Not.Empty, "the operator is told");
            Assert.That(e, Is.EqualTo(0), "the tractor's point is never put in its place");
            Assert.That(n, Is.EqualTo(0));
            Assert.That(h, Is.EqualTo(0));
        });
    }

    private static System.Collections.Generic.IEnumerable<object[]> WhatCannotBeRecorded()
    {
        yield return new object[] { "its GPS is off", (System.Func<ImplementGpsView, ImplementGpsView>)(v => v with { Enabled = false }) };
        yield return new object[] { "its GPS is not heard", (System.Func<ImplementGpsView, ImplementGpsView>)(v => v with { Heard = false }) };
        yield return new object[] { "no pose", (System.Func<ImplementGpsView, ImplementGpsView>)(v => v with { HasPose = false }) };
        yield return new object[] { "a pose more than a second old", (System.Func<ImplementGpsView, ImplementGpsView>)(v => v with { SampleMs = Now - RecordingPointPicker.MaxPoseAgeMs - 1 }) };
        yield return new object[] { "RTK float", (System.Func<ImplementGpsView, ImplementGpsView>)(v => v with { FixQuality = 5 }) };
        yield return new object[] { "not paired with the tractor's fix", (System.Func<ImplementGpsView, ImplementGpsView>)(v => v with { Paired = false }) };
    }

    [Test]
    public void A_tool_with_no_position_gives_no_implement_point()
    {
        _picker.Choice = RecordingPoint.Implement;
        _tool = new ToolPose(new Vec3(0, 0, 0), 0, false);
        Assert.That(_picker.TryGet(_tool, 1, 2, 3, out _, out _, out _, out var why), Is.False);
        Assert.That(why, Is.Not.Null);
    }

    [Test]
    public void A_gap_in_a_recording_is_told_once_and_again_after_it_has_closed()
    {
        Assert.Multiple(() =>
        {
            Assert.That(_picker.ShouldTellGap(true), Is.False);
            Assert.That(_picker.ShouldTellGap(false), Is.True, "the first fix with no point");
            Assert.That(_picker.ShouldTellGap(false), Is.False, "not at every fix");
            Assert.That(_picker.ShouldTellGap(true), Is.False);
            Assert.That(_picker.ShouldTellGap(false), Is.True, "a new gap");
        });
    }
}
