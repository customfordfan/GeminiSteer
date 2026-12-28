// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.RemoteServer;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;
using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// A low obstacle (a ditch, <see cref="ObstacleLevel.Low"/>) is shown as such: Low in the boundary list's Hard
/// cell, and drawn differently on the map (its ring's kind carries <see cref="SceneProjector.LowObstacleBit"/>).
/// The list's cell gives an obstacle the next level, hard, low, soft. Fork only.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore is a singleton
public class LowObstacleOnScreenTests
{
    [Test]
    public void The_Boundary_frame_s_hard_byte_is_0_soft_1_hard_2_low()
    {
        var dto = new BoundaryDto(new[]
        {
            new BoundaryItemDto(0, "Outer", 10, false, true),
            new BoundaryItemDto(1, "Inner 1", 0.1, false, true, IsInner: true, Low: true),
            new BoundaryItemDto(2, "Inner 2", 0.1, false, false, IsInner: true),
        }, -1, false, false, false, 0, 0, 0, false, false, false, Array.Empty<double>());

        using var r = new BinaryReader(new MemoryStream(WireCodec.EncodeBoundary(dto)));
        Assert.That(r.ReadByte(), Is.EqualTo(WireCodec.Boundary));
        int n = r.ReadInt32();
        var levels = new List<byte>();
        for (int i = 0; i < n; i++)
        {
            r.ReadInt32(); r.ReadBytes(r.ReadInt32()); r.ReadDouble(); r.ReadByte(); // index, name, area, drive-thru
            levels.Add(r.ReadByte());
            r.ReadByte(); r.ReadByte(); r.ReadSingle(); r.ReadSingle(); // inner, choice, size, circle
        }
        Assert.That(levels, Is.EqualTo(new byte[] { 1, 2, 0 }).AsCollection, "a page that reads it as a flag sees a low one hard");
    }

    [Test]
    public void A_low_obstacle_s_ring_carries_the_low_bit_and_its_choice()
    {
        var state = new ApplicationState();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings { FieldsDirectory = "" });
        using var projector = new SceneProjector(state, Substitute.For<ISectionControlService>(),
            Substitute.For<IToolPositionService>(), new ConfigurationStore(), Substitute.For<ICoverageMapService>(),
            Substitute.For<IJobService>(), Substitute.For<IConfigurationService>(), Substitute.For<IAutoSteerService>(),
            Substitute.For<ISmartWasCalibrationService>(), Substitute.For<IUdpCommunicationService>(),
            Substitute.For<INtripProfileService>(), Substitute.For<IFieldService>(), settings,
            Substitute.For<IVehicleProfileService>(), Substitute.For<IPersistentStateService>());

        var b = new Boundary { OuterBoundary = Square(0, 0, 100) };
        var ditch = Square(20, 20, 10); ditch.AtObstacle = ObstacleAction.GoRound;
        var tree = Square(60, 60, 2);
        b.AddNewObstacle(ditch);
        b.AddNewObstacle(tree);
        ditch.Level = ObstacleLevel.Low;
        state.Field.ActiveField = new Field { Name = "F", Boundary = b };

        var first = projector.BuildScene(1);
        Assert.That(first.BoundaryKind, Is.EqualTo(new byte[]
        {
            0, (byte)((1 + (int)ObstacleAction.GoRound) | SceneProjector.LowObstacleBit), 1 + (int)ObstacleAction.Turn,
        }).AsCollection);

        var page = File.ReadAllText(Path.Combine(WwwRoot(), "transport.js"));
        Assert.That(page, Does.Contain("boundaryKind[k] = kind & 0x0F").And.Contain("boundaryLow[k] = (kind & 0x10) !== 0"),
            "the page takes the choice and the low bit apart");
    }

    [Test]
    public void The_list_s_cell_sends_the_next_level_for_an_obstacle_and_the_hard_toggle_for_the_outer_boundary()
    {
        var js = File.ReadAllText(Path.Combine(WwwRoot(), "js", "hud-tools.js"));
        // Hard, low, soft; with Fork Extras › Go around, low obstacles... off (fx false) hard and soft only, as official.
        Assert.That(js, Does.Contain("const next = low ? 'soft' : it.hard ? (fx ? 'low' : 'soft') : 'hard';"));
        Assert.That(js, Does.Contain("transport.send('boundary.level|' + it.index + ':' + next)"));
        Assert.That(js, Does.Contain("transport.send('boundary.hard')"), "the outer boundary is hard or soft");
    }

    private static BoundaryPolygon Square(double e0, double n0, double side)
    {
        var p = new BoundaryPolygon();
        foreach (var (e, n) in new[] { (e0, n0), (e0 + side, n0), (e0 + side, n0 + side), (e0, n0 + side) })
            p.Points.Add(new BoundaryPoint(e, n, 0));
        p.UpdateBounds();
        return p;
    }

    private static string WwwRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "the repository's wwwroot");
        return Path.Combine(dir!.FullName, "Shared", "AgOpenWeb.RemoteServer", "wwwroot");
    }
}
