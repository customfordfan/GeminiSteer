// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services.Profile;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgOpenWeb.Services.Tests;

/// <summary>Dual wheels on the map (Vehicle > Wheels; fork only) are the vehicle profile's: a tractor with
/// dual rear wheels keeps them when its profile is opened again. A profile saved before the setting, or
/// with a value that is not a choice, has single wheels, as a new profile. The same for the tyre sizes and the cab
/// roof.</summary>
[TestFixture]
public class VehicleWheelsProfileTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "aow-vehwheels-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown() { try { Directory.Delete(_dir, true); } catch { } }

    [TestCase(0, Description = "single")]
    [TestCase(1, Description = "dual on the drive axle")]
    [TestCase(2, Description = "dual on both axles")]
    public void The_wheels_are_saved_with_the_vehicle_profile(int dualWheels)
    {
        var src = new ConfigurationStore();
        src.Vehicle.DualWheels = dualWheels;
        VehicleProfileJsonService.Save(_dir, "Tractor", src);

        var dst = new ConfigurationStore();
        dst.Vehicle.DualWheels = dualWheels == 1 ? 2 : 1; // the vehicle before
        Assert.That(VehicleProfileJsonService.Load(_dir, "Tractor", dst), Is.True);
        Assert.That(dst.Vehicle.DualWheels, Is.EqualTo(dualWheels));
    }

    [TestCase(null, Description = "saved before the setting")]
    public void A_profile_without_a_choice_has_single_wheels(int? stored)
    {
        VehicleProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var vehicle = node["vehicle"]!.AsObject();
        Assert.That(vehicle.ContainsKey("dualWheels"), Is.True, "the setting is written");
        vehicle.Remove("dualWheels");
        if (stored is int v) vehicle["dualWheels"] = v;
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Vehicle.DualWheels = 2; // the vehicle that was active before
        Assert.That(VehicleProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That(dst.Vehicle.DualWheels, Is.EqualTo(0));
    }

    // A value that is not a choice, in a file edited by hand, is refused and the vehicle before keeps its wheels
    // (official #1099).
    [TestCase(3)]
    [TestCase(-1)]
    public void A_profile_whose_wheels_are_not_a_choice_is_refused_and_the_wheels_before_kept(int stored)
    {
        VehicleProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["vehicle"]!.AsObject()["dualWheels"] = stored;
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Vehicle.DualWheels = 2; // the vehicle that was active before
        int refused = 0;
        dst.FileSettingsRefused += (_, list) => refused += list.Count;
        Assert.That(VehicleProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That(dst.Vehicle.DualWheels, Is.EqualTo(2));
        Assert.That(refused, Is.EqualTo(1));
    }

    [Test]
    public void A_new_vehicle_profile_has_single_wheels()
    {
        var store = new ConfigurationStore();
        store.Vehicle.DualWheels = 2;
        new TestVehicleProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That(store.Vehicle.DualWheels, Is.EqualTo(0));

        var saved = new ConfigurationStore();
        saved.Vehicle.DualWheels = 2;
        Assert.That(VehicleProfileJsonService.Load(_dir, "New", saved), Is.True, "the new profile is saved");
        Assert.That(saved.Vehicle.DualWheels, Is.EqualTo(0));
    }

    [Test]
    public void A_profile_in_the_older_format_has_single_wheels_and_the_picture_as_drawn()
    {
        ProfileJsonServiceV1.Save(_dir, "Older", new ConfigurationStore());
        var dst = new ConfigurationStore();
        dst.Vehicle.DualWheels = 2; // the vehicle that was active before
        dst.Vehicle.Color = 0xA6192E;
        Assert.That(ProfileJsonServiceV1.Load(_dir, "Older", dst), Is.True);
        Assert.That(dst.Vehicle.DualWheels, Is.EqualTo(0));
        Assert.That(dst.Vehicle.Color, Is.EqualTo(VehicleConfig.DefaultColor));
    }

    [Test]
    public void An_AgOpenGPS_vehicle_has_single_wheels_and_the_picture_as_drawn()
    {
        var dst = new ConfigurationStore();
        dst.Vehicle.DualWheels = 2; // the vehicle that was active before
        dst.Vehicle.Color = 0xA6192E;
        AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", dst);
        Assert.That(dst.Vehicle.DualWheels, Is.EqualTo(0));
        Assert.That(dst.Vehicle.Color, Is.EqualTo(VehicleConfig.DefaultColor));
    }

    [Test]
    public void The_tyre_sizes_are_saved_with_the_vehicle_profile()
    {
        var src = new ConfigurationStore();
        src.Vehicle.FrontTyre = "440/65R28";
        src.Vehicle.RearTyre = "540/65R38";
        VehicleProfileJsonService.Save(_dir, "Maxxum", src);

        var dst = new ConfigurationStore();
        dst.Vehicle.FrontTyre = "600/65R28"; // the vehicle before
        dst.Vehicle.RearTyre = "650/65R42";
        Assert.That(VehicleProfileJsonService.Load(_dir, "Maxxum", dst), Is.True);
        Assert.That(dst.Vehicle.FrontTyre, Is.EqualTo("440/65R28"));
        Assert.That(dst.Vehicle.RearTyre, Is.EqualTo("540/65R38"));
    }

    [TestCase(null, Description = "saved before the setting")]
    [TestCase("big", Description = "not a size")]
    public void A_profile_without_tyre_sizes_has_the_pictures_own(string? stored)
    {
        VehicleProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var vehicle = node["vehicle"]!.AsObject();
        vehicle.Remove("frontTyre");
        vehicle.Remove("rearTyre");
        if (stored != null) { vehicle["frontTyre"] = stored; vehicle["rearTyre"] = stored; }
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Vehicle.FrontTyre = "600/65R28"; // the vehicle that was active before
        dst.Vehicle.RearTyre = "650/65R42";
        Assert.That(VehicleProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That(dst.Vehicle.FrontTyre, Is.EqualTo(""));
        Assert.That(dst.Vehicle.RearTyre, Is.EqualTo(""));
    }

    [Test]
    public void A_new_an_older_and_an_AgOpenGPS_vehicle_have_the_pictures_tyres()
    {
        var store = new ConfigurationStore();
        store.Vehicle.FrontTyre = "600/65R28";
        store.Vehicle.RearTyre = "650/65R42";
        new TestVehicleProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That((store.Vehicle.FrontTyre, store.Vehicle.RearTyre), Is.EqualTo(("", "")), "new");

        ProfileJsonServiceV1.Save(_dir, "Older", new ConfigurationStore());
        store.Vehicle.FrontTyre = "600/65R28";
        store.Vehicle.RearTyre = "650/65R42";
        Assert.That(ProfileJsonServiceV1.Load(_dir, "Older", store), Is.True);
        Assert.That((store.Vehicle.FrontTyre, store.Vehicle.RearTyre), Is.EqualTo(("", "")), "older format");

        store.Vehicle.FrontTyre = "600/65R28";
        store.Vehicle.RearTyre = "650/65R42";
        AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", store);
        Assert.That((store.Vehicle.FrontTyre, store.Vehicle.RearTyre), Is.EqualTo(("", "")), "AgOpenGPS");
    }

    [Test]
    public void The_cab_roof_is_saved_with_the_vehicle_profile()
    {
        var src = new ConfigurationStore();
        src.Vehicle.CabWidth = 1.75; // the tester's Puma
        src.Vehicle.CabLength = 1.65;
        src.Vehicle.CabBack = 0.20;
        VehicleProfileJsonService.Save(_dir, "Puma", src);

        var dst = new ConfigurationStore();
        dst.Vehicle.CabWidth = 1.5; // the vehicle before
        dst.Vehicle.CabLength = 1.9;
        dst.Vehicle.CabBack = -0.1;
        Assert.That(VehicleProfileJsonService.Load(_dir, "Puma", dst), Is.True);
        Assert.That((dst.Vehicle.CabWidth, dst.Vehicle.CabLength, dst.Vehicle.CabBack), Is.EqualTo((1.75, 1.65, 0.20)));
    }

    [Test]
    public void A_profile_saved_before_the_cab_roof_has_the_pictures_own()
    {
        VehicleProfileJsonService.Save(_dir, "Old", new ConfigurationStore());
        var path = Path.Combine(_dir, "Old.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var vehicle = node["vehicle"]!.AsObject();
        Assert.That(vehicle.ContainsKey("cabWidth"), Is.True, "the setting is written");
        vehicle.Remove("cabWidth");
        vehicle.Remove("cabLength");
        vehicle.Remove("cabBack");
        File.WriteAllText(path, node.ToJsonString());

        var dst = new ConfigurationStore();
        dst.Vehicle.CabWidth = 1.75; // the vehicle that was active before
        dst.Vehicle.CabLength = 1.65;
        dst.Vehicle.CabBack = 0.20;
        Assert.That(VehicleProfileJsonService.Load(_dir, "Old", dst), Is.True);
        Assert.That((dst.Vehicle.CabWidth, dst.Vehicle.CabLength, dst.Vehicle.CabBack), Is.EqualTo((0.0, 0.0, 0.0)));
    }

    [Test]
    public void A_new_an_older_and_an_AgOpenGPS_vehicle_have_the_pictures_cab_roof()
    {
        var store = new ConfigurationStore();
        void Set() { store.Vehicle.CabWidth = 1.75; store.Vehicle.CabLength = 1.65; store.Vehicle.CabBack = 0.20; }
        (double, double, double) Roof() => (store.Vehicle.CabWidth, store.Vehicle.CabLength, store.Vehicle.CabBack);

        Set();
        new TestVehicleProfileService(_dir).CreateDefaultProfile("New", store);
        Assert.That(Roof(), Is.EqualTo((0.0, 0.0, 0.0)), "new");

        ProfileJsonServiceV1.Save(_dir, "Older", new ConfigurationStore());
        Set();
        Assert.That(ProfileJsonServiceV1.Load(_dir, "Older", store), Is.True);
        Assert.That(Roof(), Is.EqualTo((0.0, 0.0, 0.0)), "older format");

        Set();
        AgOpenGpsSettings.ApplyToStore(new System.Collections.Generic.Dictionary<string, string>(), "Imported", "Imported.xml", store);
        Assert.That(Roof(), Is.EqualTo((0.0, 0.0, 0.0)), "AgOpenGPS");
    }

    [TestCase(-1.0)]
    [TestCase(double.NaN)]
    [TestCase(VehicleConfig.MaxCabSize + 0.5)]
    public void A_cab_roof_size_that_is_not_one_is_refused_and_the_size_kept(double typed)
    {
        var store = new ConfigurationStore();
        store.Vehicle.CabWidth = 1.75;
        store.Vehicle.CabLength = 1.5;
        using var sent = SettingSource.Command(store, "test");
        store.Vehicle.CabWidth = typed;
        store.Vehicle.CabLength = typed;
        Assert.That((store.Vehicle.CabWidth, store.Vehicle.CabLength), Is.EqualTo((1.75, 1.5)));
        Assert.That(sent.Refused, Has.Count.EqualTo(2));
    }

    [TestCase(0.0)]
    [TestCase(1.75)]
    [TestCase(VehicleConfig.MaxCabSize)]
    public void A_cab_roof_size_from_0_to_the_most_is_taken(double typed)
    {
        var v = new VehicleConfig { CabWidth = typed, CabLength = typed };
        Assert.That((v.CabWidth, v.CabLength), Is.EqualTo((typed, typed)));
    }

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir)
            : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }
}
