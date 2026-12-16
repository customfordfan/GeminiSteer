// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.ImplementSteer;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Profile;
using AgOpenWeb.Services.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

[TestFixture]
[NonParallelizable]
public class ImplementPairingProfileServiceTests
{
    private string _root = null!;
    private string _vehiclesDir = null!;
    private string _toolsDir = null!;
    private string _pairingsDir = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "aow-pairings-" + Guid.NewGuid().ToString("N"));
        _vehiclesDir = Path.Combine(_root, "Documents", "Vehicles");
        _toolsDir = Path.Combine(_root, "Documents", "Tools");
        _pairingsDir = Path.Combine(_root, "Documents", "ImplementSteerPairings");
        Directory.CreateDirectory(_vehiclesDir);
        Directory.CreateDirectory(_toolsDir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Test]
    public void PerTractorImplementPairingMatrix_IsolatesProfilesAndNeverPollutesPickers()
    {
        var service = new ImplementPairingProfileService(_pairingsDir);

        var configTrailing = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var learnerA1 = new RigSlipLearner(configTrailing);
        var learnerA2 = new RigSlipLearner(configTrailing);
        var learnerB1 = new RigSlipLearner(configTrailing);

        var phi = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * Math.PI / 180.0, -0.04, 5.0, 0.02);
        var sandyA1 = new SlipCoefficients(0.84, 0.036, 0.80, 0.032);
        var firmA2 = new SlipCoefficients(0.32, 0.012, 0.35, -0.005);
        var heavyB1 = new SlipCoefficients(0.65, 0.024, 0.55, 0.015);

        for (int i = 0; i < 20; i++)
        {
            learnerA1.ImplementModel.Update(in phi, ImplementSlipPhysics.EvaluateUnclamped(in sandyA1, in phi));
            learnerA2.ImplementModel.Update(in phi, ImplementSlipPhysics.EvaluateUnclamped(in firmA2, in phi));
            learnerB1.ImplementModel.Update(in phi, ImplementSlipPhysics.EvaluateUnclamped(in heavyB1, in phi));
        }

        service.Save(learnerA1.SaveToProfile("TractorA", "Planter1"));
        service.Save(learnerA2.SaveToProfile("TractorA", "Toolbar2"));
        service.Save(learnerB1.SaveToProfile("TractorB", "Planter1"));

        // Reload each pairing independently (including case-insensitive lookup)
        var loadedA1 = new RigSlipLearner(configTrailing);
        Assert.That(loadedA1.LoadFromProfile(service.LoadOrCreate("tractora", "PLANTER1", ImplementLinkageType.Trailing)), Is.True);

        var loadedA2 = new RigSlipLearner(configTrailing);
        Assert.That(loadedA2.LoadFromProfile(service.LoadOrCreate("TractorA", "Toolbar2", ImplementLinkageType.Trailing)), Is.True);

        var loadedB1 = new RigSlipLearner(configTrailing);
        Assert.That(loadedB1.LoadFromProfile(service.LoadOrCreate("TractorB", "Planter1", ImplementLinkageType.Trailing)), Is.True);

        Assert.That(loadedA1.ImplementModel.Effective.Kg, Is.GreaterThan(0.68));
        Assert.That(loadedA2.ImplementModel.Effective.Kg, Is.LessThan(0.40));
        Assert.That(loadedB1.ImplementModel.Effective.Kg, Is.InRange(0.50, 0.72));

        // Undriven pair TractorB + Toolbar2 starts cleanly from nominal physics
        var loadedB2 = new RigSlipLearner(configTrailing);
        Assert.That(loadedB2.LoadFromProfile(service.LoadOrCreate("TractorB", "Toolbar2", ImplementLinkageType.Trailing)), Is.True);
        Assert.That(loadedB2.ImplementModel.Effective, Is.EqualTo(SlipCoefficients.NominalTrailingTool));
        Assert.That(loadedB2.ImplementModel.TrustWeight, Is.EqualTo(0.0));

        // Verify Vehicles/ and Tools/ directories and Documents/*.json remain completely untouched
        var vehService = new TestVehicleProfileService(_vehiclesDir);
        var toolService = new TestToolProfileService(_toolsDir);
        Assert.That(vehService.GetAvailableProfiles(), Is.Empty);
        Assert.That(toolService.GetAvailableProfiles(), Is.Empty);
        Assert.That(Directory.GetFiles(Path.Combine(_root, "Documents"), "*.json"), Is.Empty);
    }

    [Test]
    public void CorruptPrimaryFile_RecoversFromBackup_AndRejectsNonPsdPayload()
    {
        var service = new ImplementPairingProfileService(_pairingsDir);
        var cfg = new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing };
        var learner = new RigSlipLearner(cfg);
        var phi = ImplementSlipPhysics.ComputeBasisFeatures(8.0 * Math.PI / 180.0, 0.0, 4.5, 0.0);
        for (int i = 0; i < 12; i++)
        {
            learner.ImplementModel.Update(in phi, 0.11);
        }

        // Write twice so .bak exists with the first valid save
        var p1 = learner.SaveToProfile("Fendt724", "Planter16");
        p1.TrustedSampleCount = 12;
        service.Save(p1);

        for (int i = 0; i < 4; i++) learner.ImplementModel.Update(in phi, 0.11);
        var p2 = learner.SaveToProfile("Fendt724", "Planter16");
        p2.TrustedSampleCount = 16;
        service.Save(p2);

        string primaryPath = Path.Combine(_pairingsDir, ImplementPairingKey.BuildFileName("Fendt724", "Planter16"));
        Assert.That(File.Exists(primaryPath + AtomicJsonFile.BackupSuffix), Is.True);

        // Simulate power-cut truncated primary JSON -> must recover cleanly from .bak
        File.WriteAllText(primaryPath, "{ \"formatVersion\": 1, \"vehicleProfileName\": \"Fend");
        var recovered = service.TryLoad("Fendt724", "Planter16", ImplementLinkageType.Trailing);
        Assert.That(recovered, Is.Not.Null);
        Assert.That(recovered!.TrustedSampleCount, Is.EqualTo(12));

        // Write a semantically invalid (negative-diagonal non-PSD) matrix into BOTH primary and backup -> rejected cleanly
        var corruptProfile = learner.SaveToProfile("Fendt724", "Planter16");
        corruptProfile.ImplementSlipModel!.InfoMatrix[0] = -25.0;
        string badJson = System.Text.Json.JsonSerializer.Serialize(corruptProfile,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        File.WriteAllText(primaryPath, badJson);
        File.WriteAllText(primaryPath + AtomicJsonFile.BackupSuffix, badJson);

        var loadedAfterCorrupt = service.LoadOrCreate("Fendt724", "Planter16", ImplementLinkageType.Trailing);
        Assert.That(loadedAfterCorrupt.TrustedSampleCount, Is.EqualTo(0));
        Assert.That(loadedAfterCorrupt.ImplementSlipModel, Is.Null);
    }

    [Test]
    public void LinkageTypeChange_ResetsLearnedModelToCleanDefault()
    {
        var service = new ImplementPairingProfileService(_pairingsDir);
        var learner = new RigSlipLearner(new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing });
        var phi = ImplementSlipPhysics.ComputeBasisFeatures(0.1, 0.0, 4.5, 0.0);
        for (int i = 0; i < 10; i++) learner.ImplementModel.Update(in phi, 0.08);

        var p = learner.SaveToProfile("Tractor1", "ToolX");
        p.TrustedSampleCount = 10;
        service.Save(p);

        // User reconfigures ToolX from Trailing to RearMounted -> pairing resets safely
        var reloaded = service.LoadOrCreate("Tractor1", "ToolX", ImplementLinkageType.RearMounted);
        Assert.That(reloaded.LinkageType, Is.EqualTo(ImplementLinkageType.RearMounted));
        Assert.That(reloaded.TrustedSampleCount, Is.EqualTo(0));
        Assert.That(reloaded.ImplementSlipModel, Is.Null);
    }

    [Test]
    public void ConfigurationServiceIntegration_LoadSaveRenameDelete_TracksPairingsCleanly()
    {
        var store = new ConfigurationStore();
        var settings = Substitute.For<ISettingsService>();
        settings.Settings.Returns(new AppSettings());

        var cfg = new ConfigurationService(
            new TestVehicleProfileService(_vehiclesDir),
            new TestToolProfileService(_toolsDir),
            settings,
            store);

        Assert.That(Path.GetFullPath(cfg.PairingsDirectory), Is.EqualTo(Path.GetFullPath(_pairingsDir)));

        store.Tool.SetToolType("trailing");
        cfg.SaveProfiles("Deere8R", "Planter");
        store.Tool.SetToolType("tbt");
        cfg.SaveProfiles("Deere8R", "AirSeeder");
        store.Tool.SetToolType("trailing");
        cfg.SaveProfiles("CaseMagnum", "Planter");

        // Train Deere8R + Planter and persist via SaveProfiles
        Assert.That(cfg.LoadProfiles("Deere8R", "Planter"), Is.True);
        var learner = new RigSlipLearner(new KinematicChainConfig { LinkageType = ImplementLinkageType.Trailing });
        var phi = ImplementSlipPhysics.ComputeBasisFeatures(0.14, -0.03, 5.0, 0.02);
        for (int i = 0; i < 12; i++) learner.ImplementModel.Update(in phi, 0.13);
        var learnedProfile = learner.SaveToProfile("Deere8R", "Planter");
        learnedProfile.TrustedSampleCount = 12;
        store.ActiveImplementPairingProfile = learnedProfile;
        cfg.SaveProfiles("Deere8R", "Planter");

        // Switch tool to AirSeeder -> loads clean TBT pairing without Planter's learned coefficients
        Assert.That(cfg.LoadProfiles("Deere8R", "AirSeeder"), Is.True);
        Assert.That(store.ActiveImplementPairingProfile, Is.Not.Null);
        Assert.That(store.ActiveImplementPairingProfile!.LinkageType, Is.EqualTo(ImplementLinkageType.TowBetweenTractor));
        Assert.That(store.ActiveImplementPairingProfile.TrustedSampleCount, Is.EqualTo(0));

        // Switch back to Deere8R + Planter -> restores learned model
        Assert.That(cfg.LoadProfiles("Deere8R", "Planter"), Is.True);
        Assert.That(store.ActiveImplementPairingProfile!.TrustedSampleCount, Is.EqualTo(12));

        // Rename vehicle Deere8R -> Deere8R_410 -> pairing migrates cleanly
        Assert.That(cfg.LoadProfiles("CaseMagnum", "Planter"), Is.True); // make Deere8R non-active first so delete test later works
        Assert.That(cfg.RenameVehicleProfile("Deere8R", "Deere8R_410"), Is.True);
        Assert.That(cfg.PairingProfiles.Exists("Deere8R", "Planter"), Is.False);
        Assert.That(cfg.PairingProfiles.Exists("Deere8R_410", "Planter"), Is.True);

        // Rename tool Planter -> Planter24 -> migrates both Deere8R_410+Planter and active CaseMagnum+Planter
        Assert.That(cfg.RenameToolProfile("Planter", "Planter24"), Is.True);
        Assert.That(cfg.PairingProfiles.Exists("Deere8R_410", "Planter24"), Is.True);

        // Delete Deere8R_410 -> removes its pairing files
        Assert.That(cfg.DeleteVehicleProfile("Deere8R_410"), Is.True);
        Assert.That(cfg.PairingProfiles.Exists("Deere8R_410", "Planter24"), Is.False);
    }

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir)
            : base(NullLogger<VehicleProfileService>.Instance, dir)
        {
        }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir)
        {
        }
    }
}
