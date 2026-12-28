// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Implement;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// Choosing the point a new AB line or curve is recorded from (fork only): the tractor's pivot, or with the implement's
/// GPS working the implement's working centre (<c>RecordingPointPicker</c>). Drive AB, A+ and a recorded curve take the
/// chosen point; with the implement's chosen and not known they take none, and say why, never the tractor's.
/// </summary>
[TestFixture, NonParallelizable] // ConfigurationStore is a singleton; UDP 9990
public class RecordingPointTests
{
    private const double Behind = 3.0;
    private static readonly Wgs84 FieldOrigin = new(39.0 + 7.2345678 / 60, -(8.0 + 51.6789012 / 60));
    private long _arrivedBase;
    private MainViewModelBuilder _builder = null!;
    private MainViewModel _vm = null!;
    private LocalPlane _plane = null!;
    private string? _failure;
    private string _dataRoot = null!;
    private string? _dataRootBefore;

    [SetUp]
    public void SetUp()
    {
        _dataRootBefore = Environment.GetEnvironmentVariable(AppDataRoot.EnvVar);
        _dataRoot = Path.Combine(Path.GetTempPath(), "aow-recpoint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRoot);
        ConfigurationStore.SetInstance(new ConfigurationStore());
        var store = ConfigurationStore.Instance;
        store.NumSections = 1;
        store.Tool.SetSectionWidth(0, 600);
        store.Tool.IsToolTrailing = true;
        store.Tool.IsToolTBT = false;
        store.Tool.IsToolRearFixed = false;
        store.Tool.IsToolFrontFixed = false;
        store.Tool.TrailingHitchLength = Behind;
        store.Tool.TrailingToolToPivotLength = 0;
        store.Connections.ImplementGpsAntennaHeight = 0;   // the antenna is where the implement works
        _builder = new MainViewModelBuilder();
        _vm = _builder.Build();
        _vm.FailureReported += m => _failure = m;
        _plane = new LocalPlane(FieldOrigin, new SharedFieldProperties());
        _vm.State.Vehicle.Heading = 0;
        _vm.IsFieldOpen = true; // tracks belong to a field
        _arrivedBase = Environment.TickCount64;   // the board is heard now, not in the past
    }

    [TearDown]
    public void TearDown()
    {
        _builder.ImplementGps.Dispose();
        Environment.SetEnvironmentVariable(AppDataRoot.EnvVar, _dataRootBefore);
        try { Directory.Delete(_dataRoot, true); } catch (IOException) { }
    }

    // The tractor standing at north n facing north, its model's working centre Behind + 2 m behind it, and the board
    // heard slipM right of that, both fixes RTK fixed and of the same instant.
    private void TractorAndImplementAt(int tenths, double n, double slipM)
    {
        _vm.State.Vehicle.Easting = 0;
        _vm.State.Vehicle.Northing = n;
        _builder.ToolPositionService.Pose.Returns(new ToolPose(new Vec3(0, n - 2 - Behind, 0), 0, true));
        _builder.ImplementGps.OnCycle(new GpsCycleResult
        {
            GpsValid = true, Plane = _plane, IsToolPositionReady = true,
            FixTimeCentiseconds = (10 * 3600 + 15 * 60) * 100 + tenths * 10,
            Easting = 0, Northing = n, Heading = 0, Speed = 2, FixQuality = 4,
            HitchEasting = 0, HitchNorthing = n - 2, ToolEasting = 0, ToolNorthing = n - 2 - Behind, ToolHeadingRadians = 0,
        });
        var at = _plane.ConvertGeoCoordToWgs84(new GeoCoord(n - 2 - Behind, slipM));
        double secs = 15 * 60 + tenths / 10.0;
        int min = (int)(secs / 60);
        double sec = secs - min * 60, lat = at.Latitude, lon = -at.Longitude;
        string body = string.Create(CultureInfo.InvariantCulture,
            $"PAOGI,10{min:00}{sec:00.00},{(int)lat:00}{(lat - (int)lat) * 60:00.0000000},N,{(int)lon:000}{(lon - (int)lon) * 60:00.0000000},W,4,30,0.5,85.1,0.8,7.2,0.0,0.0,0.0,0,W1");
        byte sum = 0;
        foreach (char ch in body) sum ^= (byte)ch;
        _builder.ImplementGps.Hear(Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n"),
            _arrivedBase + tenths * 100L);
        _builder.ImplementGps.StatusTick();
    }

    private void ImplementGpsOn()
    {
        ConfigurationStore.Instance.Connections.ImplementGpsEnabled = true;
        _builder.ImplementGps.StatusTick();
        Assert.That(_builder.ImplementGps.View.Listening, Is.True, _builder.ImplementGps.View.Error);
        _builder.ImplementGps.SetLocalPlane(_plane);
        _vm.State.Field.LocalPlane = _plane;
    }

    // a line driven north from n0 to n0 + 100: the first point's easting and the line's, with the point chosen
    private double DriveLineEasting(RecordingPoint point, double slipM)
    {
        _builder.ImplementGps.Recording.Choice = point;
        _vm.StartDriveABCommand!.Execute(null);
        TractorAndImplementAt(0, 50, slipM);
        TractorAndImplementAt(1, 50, slipM);
        _vm.SetABPointCommand!.Execute(null);   // A
        TractorAndImplementAt(2, 150, slipM);
        TractorAndImplementAt(3, 150, slipM);
        _vm.SetABPointCommand.Execute(null);    // B
        Assert.That(_vm.SavedTracks, Has.Count.EqualTo(1), _failure);
        var p = _vm.SavedTracks[^1].Points;
        Assert.That(p[^1].Easting, Is.EqualTo(p[0].Easting).Within(1e-6), "a line north");
        return p[0].Easting;
    }

    [Test]
    public void Drive_AB_from_the_implement_lies_where_the_implement_drove_not_the_tractor()
    {
        ImplementGpsOn();
        TractorAndImplementAt(0, 50, 0.5);
        TractorAndImplementAt(1, 50, 0.5);
        Assert.That(_builder.ImplementGps.View.PoseReady, Is.EqualTo(1), "the implement's pose is good: " + _builder.ImplementGps.View.Why);

        double tractorLine = DriveLineEasting(RecordingPoint.Tractor, 0.5);
        _vm.SavedTracks.Clear();
        double implementLine = DriveLineEasting(RecordingPoint.Implement, 0.5);

        Assert.That(implementLine - tractorLine, Is.EqualTo(0.5).Within(0.01),
            "the implement drove 0.5 m right of the model: its line is 0.5 m right of the tractor's");
    }

    [Test]
    public void Drive_AB_from_the_implement_with_no_implement_gps_sets_no_point_and_says_why()
    {
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Implement;
        _vm.State.Vehicle.Northing = 50;
        _vm.StartDriveABCommand!.Execute(null);
        _vm.SetABPointCommand!.Execute(null);

        Assert.Multiple(() =>
        {
            Assert.That(_failure, Does.Contain("implement"));
            Assert.That(_vm.PendingPointA, Is.Null, "no A from the tractor in its place");
            Assert.That(_vm.CurrentABPointStep, Is.EqualTo(ABPointStep.SettingPointA), "still waiting for A");
        });
    }

    [Test]
    public void A_curve_from_the_implement_does_not_start_without_the_implements_gps()
    {
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Implement;
        _vm.State.Vehicle.Northing = 50;
        _vm.StartCurveRecordingCommand!.Execute(null);

        Assert.Multiple(() =>
        {
            Assert.That(_failure, Does.Contain("implement"));
            Assert.That(_vm.CurrentABCreationMode, Is.EqualTo(ABCreationMode.None), "no recording from the wrong point");
            Assert.That(_vm.RecordedCurvePointCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void A_curve_from_the_implement_starts_at_the_implements_point()
    {
        ImplementGpsOn();
        TractorAndImplementAt(0, 50, 0.5);
        TractorAndImplementAt(1, 50, 0.5);
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Implement;
        _vm.StartCurveRecordingCommand!.Execute(null);

        Assert.That(_vm.CurrentABCreationMode, Is.EqualTo(ABCreationMode.Curve), _failure);
        Assert.That(_vm.RecordedCurvePointCount, Is.EqualTo(1));
    }

    [Test]
    public void A_plus_from_the_implement_is_made_at_the_implements_place()
    {
        ImplementGpsOn();
        TractorAndImplementAt(0, 50, 0.5);
        TractorAndImplementAt(1, 50, 0.5);
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Tractor;
        _vm.CreateAPlusLine(0);
        double tractor = _vm.SavedTracks[^1].Points[0].Easting;
        _vm.SavedTracks.Clear();
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Implement;
        _vm.CreateAPlusLine(0);
        Assert.That(_vm.SavedTracks[^1].Points[0].Easting - tractor, Is.EqualTo(0.5).Within(0.01), _failure);
    }

    [Test]
    public void A_plus_from_the_implement_with_no_implement_gps_makes_no_line()
    {
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Implement;
        _vm.State.Vehicle.Easting = 5; _vm.State.Vehicle.Northing = 50;
        _vm.CreateAPlusLine(0);
        Assert.Multiple(() =>
        {
            Assert.That(_vm.SavedTracks, Is.Empty);
            Assert.That(_failure, Does.Contain("A+"));
        });
    }

    // a GPS fix reaching the view model while a curve is recorded (the tractor's pivot is State.Vehicle)
    private void FixArrives(double n) =>
        _builder.GpsService.GpsDataUpdated += NSubstitute.Raise.Event<EventHandler<GpsData>>(_builder.GpsService, new GpsData
        {
            CurrentPosition = new Position { Easting = 0, Northing = n, Heading = 0, Latitude = 1 },
            FixQuality = 4,
            IsValid = true,
        });

    [Test]
    public void A_curve_from_the_implement_records_the_implements_points_as_it_drives()
    {
        ImplementGpsOn();
        IReadOnlyList<(double Easting, double Northing)>? recorded = null;
        _builder.MapService.SetRecordingPoints(Arg.Do<IReadOnlyList<(double Easting, double Northing)>>(p => recorded = p));
        TractorAndImplementAt(0, 50, 0.5);
        TractorAndImplementAt(1, 50, 0.5);
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Implement;
        _vm.StartCurveRecordingCommand!.Execute(null);
        for (int i = 1; i <= 3; i++)
        {
            TractorAndImplementAt(1 + i, 50 + 5 * i, 0.5);
            FixArrives(50 + 5 * i);
        }

        Assert.That(recorded, Is.Not.Null.And.Count.EqualTo(4), _failure);
        Assert.That(recorded!.Select(p => p.Easting), Is.All.EqualTo(0.5).Within(0.01), "every point is the implement's, 0.5 m right of the pivot");
    }

    [Test]
    public void A_curve_from_the_implement_leaves_no_point_while_its_position_is_lost_and_tells_once()
    {
        ImplementGpsOn();
        IReadOnlyList<(double Easting, double Northing)>? recorded = null;
        _builder.MapService.SetRecordingPoints(Arg.Do<IReadOnlyList<(double Easting, double Northing)>>(p => recorded = p));
        TractorAndImplementAt(0, 50, 0.5);
        TractorAndImplementAt(1, 50, 0.5);
        _builder.ImplementGps.Recording.Choice = RecordingPoint.Implement;
        _vm.StartCurveRecordingCommand!.Execute(null);
        var told = new List<string>();
        _vm.FailureReported += told.Add;

        // the implement's GPS goes quiet: the pivot keeps driving, the pivot's points are not put in the implement's place
        System.Threading.Thread.Sleep((int)RecordingPointPicker.MaxPoseAgeMs + 100);
        for (int i = 1; i <= 3; i++)
        {
            _vm.State.Vehicle.Northing = 50 + 5 * i;
            FixArrives(50 + 5 * i);
        }

        Assert.Multiple(() =>
        {
            Assert.That(recorded, Is.Not.Null.And.Count.EqualTo(1), "only the first point, from before");
            Assert.That(told, Has.Count.EqualTo(1), "told once, not at every fix");
        });
    }
}
