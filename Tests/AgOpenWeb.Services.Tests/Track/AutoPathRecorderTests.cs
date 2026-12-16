// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Track;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.Track;

[TestFixture]
public class AutoPathRecorderTests
{
    private sealed class FakeImplementPoseSource : IImplementPoseSource
    {
        public ImplementPose Current { get; set; }
        public ImplementPose GetCurrentPose() => Current;
    }

    private sealed class FakeSectionControlService : ISectionControlService
    {
        private readonly SectionControlState[] _states;
        public FakeSectionControlService(SectionControlState[] states) => _states = states;
        public IReadOnlyList<SectionControlState> SectionStates => _states;
        public SectionMasterState MasterState { get; set; } = SectionMasterState.Auto;
        public bool IsAnySectionOn => _states.Any(s => s.IsOn);
        public int NumSections => _states.Length;
        public bool IsReversing { get; set; }
        public bool HoldPainting { get; set; }
        public event EventHandler<SectionStateChangedEventArgs>? SectionStateChanged { add { } remove { } }
        public void Update(Vec3 toolPosition, double toolHeading, double vehicleHeading, double speed) { }
        public void SetFieldContext(AgOpenWeb.Models.Sections.SectionFieldContext context) { }
        public (Vec2 left, Vec2 right) GetSectionWorldPosition(int sectionIndex, Vec3 toolPosition, double toolHeading) => default;
        public void SetSectionState(int sectionIndex, SectionButtonState state) { }
        public void SetAllSections(SectionButtonState state) { }
        public void TurnAllOff() { }
        public void SetAllAuto() { }
        public void RecalculateSectionPositions() { }
        public ushort GetSectionBits() => 0;
        public ulong GetSectionBits64() => 0;
    }

    private static ISectionControlService CreateMockSections(SectionControlState[] states) =>
        new FakeSectionControlService(states);

    [Test]
    public void RowLateralPosition_CentersSymmetricArray()
    {
        // 4 rows at 0.762 m -> -1.143, -0.381, +0.381, +1.143
        Assert.That(AutoPathRecorderService.RowLateralPosition(0, 4, 0.762, 0), Is.EqualTo(-1.143).Within(1e-6));
        Assert.That(AutoPathRecorderService.RowLateralPosition(1, 4, 0.762, 0), Is.EqualTo(-0.381).Within(1e-6));
        Assert.That(AutoPathRecorderService.RowLateralPosition(2, 4, 0.762, 0), Is.EqualTo(0.381).Within(1e-6));
        Assert.That(AutoPathRecorderService.RowLateralPosition(3, 4, 0.762, 0), Is.EqualTo(1.143).Within(1e-6));
    }

    [Test]
    public void SourcePass_GeneratesSplitFiniteRowsPerSectionAndIncrementsPassIndex()
    {
        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 6;
        store.Tool.AutoPathRowSpacing = 0.762;
        store.Tool.AutoPathRowLateralOffset = 0.0;
        store.Tool.AutoPathRowLongitudinalOffset = 0.0;

        // 2 sections: left [-2.286, 0], right [0, +2.286]
        var leftSec = new SectionControlState { Index = 0, PositionLeft = -2.286, PositionRight = 0.0, IsOn = true };
        var rightSec = new SectionControlState { Index = 1, PositionLeft = 0.0, PositionRight = 2.286, IsOn = true };
        var sections = CreateMockSections(new[] { leftSec, rightSec });
        var pose = new FakeImplementPoseSource();
        var recorder = new AutoPathRecorderService(store, pose, sections);

        recorder.Start("2026 Corn 6R");
        Assert.That(recorder.IsRecording, Is.True);

        var produced = new List<TrackModel>();

        // Drive north 0..30 m with both sections ON
        for (double n = 0; n <= 30; n += 1.0)
        {
            pose.Current = new ImplementPose(0, n, 0, IsReady: true);
            produced.AddRange(recorder.Sample());
        }
        Assert.That(produced, Is.Empty, "No rows should finalize while sections stay ON");

        // Turn right section OFF (point row) and continue north 31..50 m
        rightSec.IsOn = false;
        for (double n = 31; n <= 50; n += 1.0)
        {
            pose.Current = new ImplementPose(0, n, 0, IsReady: true);
            produced.AddRange(recorder.Sample());
        }
        Assert.That(produced, Has.Count.EqualTo(3), "Right 3 rows should finalize when right section turns OFF");
        Assert.That(produced.All(t => t.Type == TrackType.Row && t.RowMeta?.SourcePassIndex == 1), Is.True);
        Assert.That(produced.Select(t => t.RowMeta!.RowIndexInPass), Is.EquivalentTo(new[] { 3, 4, 5 }));

        // Headland turn: all sections OFF -> left 3 rows finalize and pass increments to 2
        leftSec.IsOn = false;
        pose.Current = new ImplementPose(0, 51, 0, IsReady: true);
        produced.AddRange(recorder.Sample());
        Assert.That(produced, Has.Count.EqualTo(6));
        Assert.That(recorder.CurrentPassIndex, Is.EqualTo(2));

        // Pass 2 going south for 20 m with both sections ON
        leftSec.IsOn = true;
        rightSec.IsOn = true;
        for (double n = 50; n >= 30; n -= 1.0)
        {
            pose.Current = new ImplementPose(4.572, n, Math.PI, IsReady: true);
            produced.AddRange(recorder.Sample());
        }

        produced.AddRange(recorder.Stop());
        Assert.That(recorder.IsRecording, Is.False);
        Assert.That(produced, Has.Count.EqualTo(12));
        Assert.That(produced.Count(t => t.RowMeta?.SourcePassIndex == 2), Is.EqualTo(6));

        // Verify exact lateral spacing on Pass 1 Row 0 (-1.905 m) and Row 5 (+1.905 m)
        var p1r0 = produced.First(t => t.RowMeta!.SourcePassIndex == 1 && t.RowMeta.RowIndexInPass == 0);
        var p1r5 = produced.First(t => t.RowMeta!.SourcePassIndex == 1 && t.RowMeta.RowIndexInPass == 5);
        Assert.That(p1r0.Points[0].Easting, Is.EqualTo(-1.905).Within(0.01));
        Assert.That(p1r5.Points[0].Easting, Is.EqualTo(1.905).Within(0.01));
    }

    [Test]
    public void ShortClutchChatter_UnderMinLengthIsDiscarded()
    {
        var store = new ConfigurationStore();
        store.Tool.AutoPathRowCount = 2;
        store.Tool.AutoPathRowSpacing = 0.762;

        var sec = new SectionControlState { Index = 0, PositionLeft = -2.0, PositionRight = 2.0, IsOn = true };
        var pose = new FakeImplementPoseSource();
        var recorder = new AutoPathRecorderService(store, pose, CreateMockSections(new[] { sec }));

        recorder.Start("Short");
        for (double n = 0; n <= 3.0; n += 1.0)
        {
            pose.Current = new ImplementPose(0, n, 0, IsReady: true);
            recorder.Sample();
        }
        var rows = recorder.Stop();
        Assert.That(rows, Is.Empty);
    }

    [Test]
    public void GeoJsonRoundTrip_PreservesAutoPathRowMetadata()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aow-ap-meta-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var meta = new RowMetadata("ap-20260420", "2026 Corn 24R", 0.762, SourcePassIndex: 3, RowIndexInPass: 11);
            var row = TrackModel.FromRow("2026 Corn 24R P3 R12", new List<Vec3>
            {
                new(0, 0, 0),
                new(0, 50, 0),
                new(0, 100, 0),
            }, meta);

            var field = new Models.Field
            {
                Name = "AutoPathField",
                DirectoryPath = dir,
                Origin = new Models.Position { Latitude = 41.5, Longitude = -93.5 },
            };
            GeoJsonFieldService.Save(field, new[] { row });
            var loaded = TrackFile.Load(dir, passWidth: 18.288);

            Assert.That(loaded, Has.Count.EqualTo(1));
            Assert.That(loaded[0].RowMeta, Is.Not.Null);
            Assert.That(loaded[0].RowMeta!.RowSetId, Is.EqualTo("ap-20260420"));
            Assert.That(loaded[0].RowMeta.RowSetName, Is.EqualTo("2026 Corn 24R"));
            Assert.That(loaded[0].RowMeta.RowSpacingMeters, Is.EqualTo(0.762).Within(1e-6));
            Assert.That(loaded[0].RowMeta.SourcePassIndex, Is.EqualTo(3));
            Assert.That(loaded[0].RowMeta.RowIndexInPass, Is.EqualTo(11));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void SimplifyDouglasPeucker_ReducesStraightLineToEndpoints()
    {
        var pts = Enumerable.Range(0, 101).Select(i => new Vec3(0, i, 0)).ToList();
        var simplified = AutoPathRecorderService.SimplifyDouglasPeucker(pts, 0.02);
        Assert.That(simplified, Has.Count.EqualTo(2));
        Assert.That(simplified[0].Northing, Is.EqualTo(0));
        Assert.That(simplified[1].Northing, Is.EqualTo(100));
    }
}
