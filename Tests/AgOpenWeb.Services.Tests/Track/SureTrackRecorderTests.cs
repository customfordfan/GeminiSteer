// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Tool;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.GeoJson;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Track;
using AgOpenWeb.Services.Tool;
using NSubstitute;
using NUnit.Framework;
using TrackModel = AgOpenWeb.Models.Track.Track;

namespace AgOpenWeb.Services.Tests.Track;

[TestFixture]
public class SureTrackRecorderTests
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
        public bool ImplementPlaceMissing { get; set; }
        public double WorkSideShift { get; set; }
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

    /// <summary>Each row lies in its own section, wherever that is: sections of other widths, an offset implement.</summary>
    [Test]
    public void A_row_lies_in_its_section_and_follows_it_on_and_off()
    {
        var store = new ConfigurationStore { NumSections = 3 };
        store.Tool.RowsPerSection = 2;
        store.Tool.SetSectionWidth(0, 100);
        store.Tool.SetSectionWidth(1, 200);
        store.Tool.SetSectionWidth(2, 100);
        // 4 m wide, 0.5 m to the right of the tractor's line.
        var states = new[]
        {
            new SectionControlState { Index = 0, PositionLeft = -1.5, PositionRight = -0.5, IsOn = true },
            new SectionControlState { Index = 1, PositionLeft = -0.5, PositionRight = 1.5, IsOn = false },
            new SectionControlState { Index = 2, PositionLeft = 1.5, PositionRight = 2.5, IsOn = true },
        };
        var pose = new FakeImplementPoseSource();
        var recorder = new SureTrackRecorderService(store, pose, CreateMockSections(states));

        recorder.Start();
        for (double n = 0; n <= 20; n += 1.0)
        {
            pose.Current = new ImplementPose(0, n, 0, IsReady: true);
            recorder.Sample();
        }
        var rows = recorder.Stop();

        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(r => r.RowMeta!.RowIndexInPass), Is.EqualTo(new[] { 0, 1, 4, 5 }), "the middle section was off");
            Assert.That(rows.Select(r => r.Points[0].Easting), Is.EqualTo(new[] { -1.25, -0.75, 1.75, 2.25 }).Within(1e-9));
            Assert.That(rows.Select(r => r.RowMeta!.RowsInPass), Is.All.EqualTo(6), "the implement's six, whichever were on");
            Assert.That(rows[0].RowMeta!.RowSpacingMeters, Is.EqualTo(0.7).Within(1e-9), "3.5 m from the first row to the sixth");
        });
    }

    [Test]
    public void With_one_row_a_section_the_rows_are_the_sections()
    {
        var store = new ConfigurationStore { NumSections = 24 };
        store.Tool.SetAllSectionWidths(76.2);
        Assert.Multiple(() =>
        {
            Assert.That(store.Tool.RowsPerSection, Is.EqualTo(1), "by default");
            Assert.That(ImplementRows.Count(store), Is.EqualTo(24));
            Assert.That(ImplementRows.Spacing(store), Is.EqualTo(0.762).Within(1e-9));
        });
        // The same planter with a clutch on every two rows.
        store.NumSections = 12;
        store.Tool.SetAllSectionWidths(152.4);
        store.Tool.RowsPerSection = 2;
        Assert.Multiple(() =>
        {
            Assert.That(ImplementRows.Count(store), Is.EqualTo(24));
            Assert.That(ImplementRows.Spacing(store), Is.EqualTo(0.762).Within(1e-9));
        });
    }

    [Test]
    public void SourcePass_GeneratesSplitFiniteRowsPerSectionAndIncrementsPassIndex()
    {
        var store = new ConfigurationStore();
        store.NumSections = 2;
        store.Tool.SetAllSectionWidths(228.6);
        store.Tool.RowsPerSection = 3;
        store.Tool.SureTrackRowLateralOffset = 0.0;
        store.Tool.SureTrackRowLongitudinalOffset = 0.0;

        // 2 sections: left [-2.286, 0], right [0, +2.286]
        var leftSec = new SectionControlState { Index = 0, PositionLeft = -2.286, PositionRight = 0.0, IsOn = true };
        var rightSec = new SectionControlState { Index = 1, PositionLeft = 0.0, PositionRight = 2.286, IsOn = true };
        var sections = CreateMockSections(new[] { leftSec, rightSec });
        var pose = new FakeImplementPoseSource();
        var recorder = new SureTrackRecorderService(store, pose, sections);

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

    /// <summary>Tillage driven with the sections on all the way: out north, a U-turn of <paramref name="radius"/>, back
    /// south beside it.</summary>
    [TestCase(6.0)]
    [TestCase(10.0)]
    public void Turned_about_with_the_sections_on_is_another_pass_without_the_turn(double radius)
    {
        var store = new ConfigurationStore { NumSections = 1 };
        store.Tool.SetSectionWidth(0, 304);
        store.Tool.RowsPerSection = 4;
        var pose = new FakeImplementPoseSource();
        var recorder = new SureTrackRecorderService(store, pose, CreateMockSections(new[]
            { new SectionControlState { Index = 0, PositionLeft = -1.52, PositionRight = 1.52, IsOn = true } }));
        recorder.Start();
        var rows = new List<TrackModel>();
        void At(double e, double n, double h)
        {
            pose.Current = new ImplementPose(e, n, h, IsReady: true);
            rows.AddRange(recorder.Sample());
        }
        for (double n = 0; n <= 100; n += 0.5) At(0, n, 0);
        for (double a = 0.5 / radius; a < Math.PI; a += 0.5 / radius)
            At(radius - radius * Math.Cos(a), 100 + radius * Math.Sin(a), a);
        for (double n = 100; n >= 0; n -= 0.5) At(2 * radius, n, Math.PI);
        rows.AddRange(recorder.Stop());

        var first = rows.Where(r => r.RowMeta!.SourcePassIndex == 1).SelectMany(r => r.Points).ToList();
        var second = rows.Where(r => r.RowMeta!.SourcePassIndex == 2).SelectMany(r => r.Points).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(8), "two passes of four rows");
            Assert.That(first.Max(p => p.Northing), Is.InRange(99, 102), "cut where the turn began");
            Assert.That(first.Max(p => Math.Abs(p.Easting)), Is.LessThan(1.14 + 0.25));
            Assert.That(second.Min(p => Math.Abs(p.Easting - 2 * radius)), Is.EqualTo(0.38).Within(0.05));
            Assert.That(second.Max(p => p.Northing), Is.InRange(88, 101), "from where it ran straight again");
        });
    }

    [Test]
    public void ShortClutchChatter_UnderMinLengthIsDiscarded()
    {
        var store = new ConfigurationStore();
        store.NumSections = 1;
        store.Tool.SetSectionWidth(0, 400);
        store.Tool.RowsPerSection = 2;

        var sec = new SectionControlState { Index = 0, PositionLeft = -2.0, PositionRight = 2.0, IsOn = true };
        var pose = new FakeImplementPoseSource();
        var recorder = new SureTrackRecorderService(store, pose, CreateMockSections(new[] { sec }));

        recorder.Start("Short");
        for (double n = 0; n <= 3.0; n += 1.0)
        {
            pose.Current = new ImplementPose(0, n, 0, IsReady: true);
            recorder.Sample();
        }
        var rows = recorder.Stop();
        Assert.That(rows, Is.Empty);
    }

    /// <summary>With no implement receiver the strips are recorded from the tractor, as contour strips were: its pivot
    /// and heading from the first update, whatever hangs behind it, and never the place calculated for the implement.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void With_no_implement_receiver_the_place_is_the_tractors(bool towed)
    {
        var store = new ConfigurationStore();
        store.Tool.IsToolTrailing = towed;
        store.Tool.IsToolRearFixed = !towed;
        var tool = new ToolPositionService(store);
        var source = new ToolPositionImplementPoseSource(tool, new ImplementSectionHeading(store));
        Assert.That(source.GetCurrentPose().IsReady, Is.False, "no place yet");

        tool.Update(new Vec3(3, 4, 0), 0.5);
        var first = source.GetCurrentPose();
        Assert.That(first, Is.EqualTo(new ImplementPose(3, 4, 0.5, true, FromTractor: true)));

        // Round a bend the implement trails inside the tractor: the strip stays on the tractor's way.
        for (int i = 1; i <= 60; i++) tool.Update(new Vec3(10 * Math.Sin(i * 0.03), 10 * Math.Cos(i * 0.03), 0), Math.PI / 2 + i * 0.03);
        var bend = source.GetCurrentPose();
        Assert.That(new[] { bend.Easting, bend.Northing }, Is.EqualTo(new[] { 10 * Math.Sin(1.8), 10 * Math.Cos(1.8) }).Within(1e-9));
    }

    /// <summary>With the implement's own receiver followed, the rows are recorded where it puts the implement, as the
    /// painted area is, even measured dead in line with the model. With Implement GPS off they are the tractor's; with it
    /// on and the receiver lost, or never come up, the place is lost: the source never changes by itself.</summary>
    [Test]
    public void The_rows_are_recorded_where_the_implements_receiver_puts_them()
    {
        var tool = Substitute.For<IToolPositionService>();
        tool.HitchPosition.Returns(new Vec3(100, 50, 0));
        tool.ToolPosition.Returns(new Vec3(100, 44, 0)); // 6 m behind the pin, going north
        tool.Pose.Returns(new ToolPose(new Vec3(100, 44, 0), 0, HasPosition: true) { Pivot = new Vec3(100, 51, 0) });
        tool.IsToolPositionReady.Returns(true);
        var store = new ConfigurationStore();
        store.Tool.IsToolTrailing = true;
        store.Tool.IsToolRearFixed = false;
        var heading = new ImplementSectionHeading(store);
        var source = new ToolPositionImplementPoseSource(tool, heading);

        var none = source.GetCurrentPose();
        Assert.That((none.Easting, none.Northing, none.FromTractor, none.SourceLost),
            Is.EqualTo((100.0, 51.0, true, false)), "Implement GPS off");
        store.Connections.ImplementGpsEnabled = true;
        Assert.That(source.GetCurrentPose().SourceLost, Is.True, "on, never come up");

        // Slid downhill to the left: the implement's receiver has it turned 2 degrees about the pin.
        long now = Environment.TickCount64;
        heading.Set(2.0 * Math.PI / 180, now);
        heading.Place(tool.HitchPosition, tool.ToolPosition, 0, 2, now); // the control tick
        var real = source.GetCurrentPose();
        Assert.Multiple(() =>
        {
            Assert.That(real.Easting, Is.EqualTo(100 - 6 * Math.Sin(2.0 * Math.PI / 180)).Within(1e-9), "21 cm to the left");
            Assert.That(real.Northing, Is.EqualTo(50 - 6 * Math.Cos(2.0 * Math.PI / 180)).Within(1e-9));
            Assert.That(real.HeadingRadians, Is.EqualTo(2.0 * Math.PI / 180).Within(1e-9));
            Assert.That(real.IsReady && !real.FromTractor, Is.True);
        });

        heading.Set(0, now, followed: true); // measured in line with the model: still the implement's
        heading.Place(tool.HitchPosition, tool.ToolPosition, 0, 2, now);
        Assert.That(source.GetCurrentPose(), Is.EqualTo(new ImplementPose(100, 44, 0, true)));

        heading.Set(0, now); // the receiver lost
        heading.Place(tool.HitchPosition, tool.ToolPosition, 0, 2, now);
        Assert.That(source.GetCurrentPose().SourceLost, Is.True);
        heading.Set(0.03, now);
        heading.Place(tool.HitchPosition, tool.ToolPosition, 0, 2, now + ImplementSectionHeading.StaleMs + 1);
        Assert.That(source.GetCurrentPose().SourceLost, Is.True, "a turn gone stale");

        store.Connections.ImplementGpsEnabled = false; // the operator's own choice of the tractor
        Assert.That(source.GetCurrentPose().SourceLost, Is.False);
    }

    [Test]
    public void With_the_place_lost_the_rows_end_and_none_are_recorded_until_it_is_back()
    {
        var store = new ConfigurationStore { NumSections = 1 };
        var pose = new FakeImplementPoseSource();
        var sections = CreateMockSections(new[] { new SectionControlState { Index = 0, PositionLeft = -1, PositionRight = 1, IsOn = true } });
        var recorder = new SureTrackRecorderService(store, pose, sections);
        recorder.Start();
        var rows = new List<TrackModel>();
        for (int i = 0; i <= 60; i++)
        {
            bool lost = i is > 20 and < 40;
            pose.Current = new ImplementPose(0, i, 0, true, lost, SourceLost: lost);
            rows.AddRange(recorder.Sample());
        }
        rows.AddRange(recorder.Stop());
        Assert.That(rows.Select(r => (r.Points[0].Northing, r.Points[^1].Northing)),
            Is.EqualTo(new[] { (0.0, 20.0), (40.0, 60.0) }));
    }

    /// <summary>The rows' ahead or behind is measured from the implement: from the tractor's place it is not added.</summary>
    [TestCase(false, 12.0)]
    [TestCase(true, 10.0)]
    public void Ahead_or_behind_is_added_to_the_implements_place_only(bool fromTractor, double firstNorthing)
    {
        var store = new ConfigurationStore { NumSections = 1 };
        store.Tool.SureTrackRowLongitudinalOffset = 2;
        var pose = new FakeImplementPoseSource();
        var sections = CreateMockSections(new[] { new SectionControlState { Index = 0, PositionLeft = -1, PositionRight = 1, IsOn = true } });
        var recorder = new SureTrackRecorderService(store, pose, sections);
        recorder.Start();
        for (int i = 0; i <= 20; i++)
        {
            pose.Current = new ImplementPose(0, 10 + i, 0, true, fromTractor);
            recorder.Sample();
        }
        Assert.That(recorder.Stop()[0].Points[0].Northing, Is.EqualTo(firstNorthing).Within(0.01));
    }

    [Test]
    public void Two_recordings_begun_in_the_same_second_are_two_row_sets()
    {
        var recorder = new SureTrackRecorderService(new ConfigurationStore(), new FakeImplementPoseSource(),
            CreateMockSections(Array.Empty<SectionControlState>()));
        var ids = new List<string?>();
        for (int i = 0; i < 5; i++)
        {
            recorder.Start();
            ids.Add(recorder.ActiveRowSetId);
            recorder.Stop();
        }
        Assert.That(ids, Is.Unique);
    }

    [Test]
    public void GeoJsonRoundTrip_PreservesSureTrackRowMetadata()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aow-ap-meta-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var meta = new RowMetadata("ap-20260420", "2026 Corn 24R", 0.762, SourcePassIndex: 3, RowIndexInPass: 11, RowsInPass: 24);
            var row = TrackModel.FromRow("2026 Corn 24R P3 R12", new List<Vec3>
            {
                new(0, 0, 0),
                new(0, 50, 0),
                new(0, 100, 0),
            }, meta);

            var field = new Models.Field
            {
                Name = "SureTrackField",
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
            Assert.That(loaded[0].RowMeta.RowsInPass, Is.EqualTo(24));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [TestCase(0)]
    [TestCase(-4)]
    [TestCase(1_000_000)]
    public void A_row_count_no_implement_has_is_read_as_not_known(int rowsInPass)
    {
        var dir = Path.Combine(Path.GetTempPath(), "aow-st-rows-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var row = TrackModel.FromRow("R", new List<Vec3> { new(0, 0, 0), new(0, 50, 0) },
                new RowMetadata("st", "Corn", 0.762, 1, 0, RowsInPass: 24));
            GeoJsonFieldService.Save(new Models.Field { Name = "F", DirectoryPath = dir,
                Origin = new Models.Position { Latitude = 41.5, Longitude = -93.5 } }, new[] { row });
            var file = Path.Combine(dir, "field.geojson");
            var text = File.ReadAllText(file);
            Assert.That(text, Does.Match("\"rowsInPass\": ?24"));
            File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, "(\"rowsInPass\": ?)24", "${1}" + rowsInPass));
            Assert.That(TrackFile.Load(dir, passWidth: 18.288)[0].RowMeta!.RowsInPass, Is.Zero);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Test]
    public void SimplifyDouglasPeucker_ReducesStraightLineToEndpoints()
    {
        var pts = Enumerable.Range(0, 101).Select(i => new Vec3(0, i, 0)).ToList();
        var simplified = SureTrackRecorderService.SimplifyDouglasPeucker(pts, 0.02);
        Assert.That(simplified, Has.Count.EqualTo(2));
        Assert.That(simplified[0].Northing, Is.EqualTo(0));
        Assert.That(simplified[1].Northing, Is.EqualTo(100));
    }
}
