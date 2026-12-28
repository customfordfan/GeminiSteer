// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Services;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Phase 6 of #346: Rename / Delete on the profile services and the
/// active-profile policy applied in ConfigurationService.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ProfileRenameDeleteTests
{
    private string _tempRoot = null!;
    private string _vehiclesDir = null!;
    private string _toolsDir = null!;
    private TestVehicleProfileService _vehicleService = null!;
    private TestToolProfileService _toolService = null!;
    private ISettingsService _settingsService = null!;
    private AppSettings _settings = null!;
    private ConfigurationService _configService = null!;

    [SetUp]
    public void SetUp()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "AgOpenWeb-RenameDelete-" + Guid.NewGuid().ToString("N"));
        _vehiclesDir = Path.Combine(_tempRoot, "Vehicles");
        _toolsDir = Path.Combine(_tempRoot, "Tools");
        Directory.CreateDirectory(_vehiclesDir);
        Directory.CreateDirectory(_toolsDir);

        _vehicleService = new TestVehicleProfileService(_vehiclesDir);
        _toolService = new TestToolProfileService(_toolsDir);

        _settings = new AppSettings();
        _settingsService = Substitute.For<ISettingsService>();
        _settingsService.Settings.Returns(_settings);

        _configService = new ConfigurationService(_vehicleService, _toolService, _settingsService, ConfigurationStore.Instance);
        ConfigurationStore.SetInstance(new ConfigurationStore());
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    // ── Vehicle service direct tests ───────────────────────────────────

    [Test]
    public void Rename_RoundTrips()
    {
        WriteVehicleFile("Old");
        Assert.That(_vehicleService.Rename("Old", "New"), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Old.json")), Is.False);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "New.json")), Is.True);
    }

    [Test]
    public void Rename_CaseOnlyAllowed()
    {
        WriteVehicleFile("MyTractor");
        Assert.That(_vehicleService.Rename("MyTractor", "mytractor"), Is.True);
        // On case-insensitive filesystems both names refer to the same
        // file; assert the *content* survived (the file exists).
        var path = Directory.GetFiles(_vehiclesDir, "*.json")[0];
        Assert.That(File.Exists(path), Is.True);
    }

    [Test]
    public void Rename_CollisionBlocked()
    {
        WriteVehicleFile("A");
        WriteVehicleFile("B");
        Assert.That(_vehicleService.Rename("A", "B"), Is.False);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "A.json")), Is.True,
            "Source must be preserved when target exists");
    }

    [Test]
    public void Rename_MissingSourceReturnsFalse()
    {
        Assert.That(_vehicleService.Rename("DoesNotExist", "Whatever"), Is.False);
    }

    [Test]
    public void Delete_FileGoneAndReturnsTrue()
    {
        WriteVehicleFile("ToDelete");
        Assert.That(_vehicleService.Delete("ToDelete"), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "ToDelete.json")), Is.False);
    }

    [Test]
    public void Delete_MissingFileReturnsFalse()
    {
        Assert.That(_vehicleService.Delete("DoesNotExist"), Is.False);
    }

    // ── Tool service mirrors the vehicle service ───────────────────────

    [Test]
    public void Tool_Rename_RoundTrips()
    {
        WriteToolFile("Old");
        Assert.That(_toolService.Rename("Old", "New"), Is.True);
        Assert.That(File.Exists(Path.Combine(_toolsDir, "New.json")), Is.True);
    }

    [Test]
    public void Tool_Delete_FileGone()
    {
        WriteToolFile("ToDelete");
        Assert.That(_toolService.Delete("ToDelete"), Is.True);
        Assert.That(File.Exists(Path.Combine(_toolsDir, "ToDelete.json")), Is.False);
    }

    // ── ConfigurationService policy: active profile ────────────────────

    [Test]
    public void DeleteVehicleProfile_BlockedWhenActive()
    {
        WriteVehicleFile("ActiveOne");
        _configService.Store.ActiveVehicleProfileName = "ActiveOne";

        Assert.That(_configService.DeleteVehicleProfile("ActiveOne"), Is.False);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "ActiveOne.json")), Is.True);
    }

    [Test]
    public void DeleteVehicleProfile_AllowedWhenNotActive()
    {
        WriteVehicleFile("ActiveOne");
        WriteVehicleFile("OtherOne");
        _configService.Store.ActiveVehicleProfileName = "ActiveOne";

        Assert.That(_configService.DeleteVehicleProfile("OtherOne"), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "OtherOne.json")), Is.False);
    }

    [Test]
    public void DeleteToolProfile_BlockedWhenActive()
    {
        WriteToolFile("ActiveTool");
        _configService.Store.ActiveToolProfileName = "ActiveTool";

        Assert.That(_configService.DeleteToolProfile("ActiveTool"), Is.False);
        Assert.That(File.Exists(Path.Combine(_toolsDir, "ActiveTool.json")), Is.True);
    }

    [Test]
    public void RenameVehicleProfile_UpdatesActivePointerWhenActive()
    {
        WriteVehicleFile("OldName");
        _configService.Store.ActiveVehicleProfileName = "OldName";
        _settings.LastUsedVehicleProfile = "OldName";

        Assert.That(_configService.RenameVehicleProfile("OldName", "NewName"), Is.True);
        Assert.That(_configService.Store.ActiveVehicleProfileName, Is.EqualTo("NewName"));
        Assert.That(_settings.LastUsedVehicleProfile, Is.EqualTo("NewName"),
            "LastUsedVehicleProfile must follow the rename of the active profile");
    }

    [Test]
    public void RenameVehicleProfile_LeavesActiveAloneWhenRenamingNonActive()
    {
        WriteVehicleFile("Other");
        _configService.Store.ActiveVehicleProfileName = "Active";
        _settings.LastUsedVehicleProfile = "Active";

        Assert.That(_configService.RenameVehicleProfile("Other", "Renamed"), Is.True);
        Assert.That(_configService.Store.ActiveVehicleProfileName, Is.EqualTo("Active"));
        Assert.That(_settings.LastUsedVehicleProfile, Is.EqualTo("Active"));
    }

    [Test]
    public void RenameVehicleProfile_TakesItsAutoSteerSettingsWithIt()
    {
        // Fork (Sourcery on fork #407): the AutoSteer file stayed under the old name, and the
        // renamed profile loaded the defaults: gains, Minimum To Move, the WAS zero, the sides.
        var store = _configService.Store;
        store.ActiveVehicleProfileName = "Tractor";
        store.AutoSteer.ProportionalGain = 77;
        store.AutoSteer.WasOffset = 321;
        store.AutoSteer.SideBalance = 12;
        store.AutoSteer.SideMinExtra = -4;
        _configService.SaveProfiles("Tractor", "Tool");

        Assert.That(_configService.RenameVehicleProfile("Tractor", "Puma 7"), Is.True);
        store.AutoSteer.ResetToDefaults();
        Assert.That(_configService.LoadProfiles("Puma 7", "Tool"), Is.True);

        Assert.That((store.AutoSteer.ProportionalGain, store.AutoSteer.WasOffset, store.AutoSteer.SideBalance, store.AutoSteer.SideMinExtra),
            Is.EqualTo((77, 321, 12, -4)));
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json")), Is.False, "moved, not copied");
    }

    [Test]
    public void RenameVehicleProfile_WithNoAutoSteerFile_DoesNotTakeADeletedProfilesOne()
    {
        // Sourcery on fork #464: a profile's delete leaves its AutoSteer file, and a profile with
        // none of its own renamed to that name loaded the deleted profile's gains and WAS zero.
        WriteVehicleFile("Old");
        File.WriteAllText(Path.Combine(_vehiclesDir, "Gone.AutoSteer.json"), "{\"ProportionalGain\":99}");

        Assert.That(_configService.RenameVehicleProfile("Old", "Gone"), Is.True);

        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Gone.json")), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Gone.AutoSteer.json")), Is.False, "the deleted profile's settings are not the renamed one's");
    }

    [Test]
    public void RenameVehicleProfile_ByLetterCaseAlone_KeepsItsAutoSteerFile()
    {
        var store = _configService.Store;
        store.ActiveVehicleProfileName = "puma";
        store.AutoSteer.ProportionalGain = 66;
        _configService.SaveProfiles("puma", "Tool");

        Assert.That(_configService.RenameVehicleProfile("puma", "Puma"), Is.True);
        store.AutoSteer.ResetToDefaults();
        Assert.That(_configService.LoadProfiles("Puma", "Tool"), Is.True);

        Assert.That(store.AutoSteer.ProportionalGain, Is.EqualTo(66));
    }

    [TestCase("../Outside")]
    [TestCase("Sub/Inside")]
    public void RenameVehicleProfile_ToANameOutOfTheFolder_IsRefusedAndMovesNothing(string newName)
    {
        // Sourcery on fork #464: the rename moves and overwrites files by the name; the screens
        // refuse such names, and so does the service.
        WriteVehicleFile("Tractor");
        File.WriteAllText(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json"), "{\"ProportionalGain\":77}");
        Directory.CreateDirectory(Path.Combine(_vehiclesDir, "Sub"));
        string outsideSidecar = Path.GetFullPath(Path.Combine(_vehiclesDir, newName + ".AutoSteer.json"));
        File.WriteAllText(outsideSidecar, "{\"ProportionalGain\":5}");

        Assert.That(_configService.RenameVehicleProfile("Tractor", newName), Is.False);

        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.json")), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json")), Is.True);
        Assert.That(File.ReadAllText(outsideSidecar), Does.Contain(":5"), "the file there is left alone");
        Assert.That(File.Exists(Path.GetFullPath(Path.Combine(_vehiclesDir, newName + ".json"))), Is.False);
    }

    [Test]
    public void RenameVehicleProfile_WhoseAutoSteerFileCantFollow_IsPutBack()
    {
        // Sourcery on fork #464: the AutoSteer file's move failed in silence and the renamed
        // profile loaded the defaults. A folder where the file should go makes the move fail.
        var store = _configService.Store;
        store.ActiveVehicleProfileName = "Tractor";
        store.AutoSteer.ProportionalGain = 77;
        _configService.SaveProfiles("Tractor", "Tool");
        Directory.CreateDirectory(Path.Combine(_vehiclesDir, "Puma.AutoSteer.json"));

        // Sourcery on fork #513: what the disk said is thrown, not a false read as "name taken".
        var ex = Assert.Throws<IOException>(() => _configService.RenameVehicleProfile("Tractor", "Puma"));
        Assert.That(ex!.Message, Does.Contain("AutoSteer settings could not be renamed").And.Contain("keeps its name"));

        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.json")), Is.True, "the rename put back");
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Puma.json")), Is.False);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json")), Is.True);
        Assert.That(store.ActiveVehicleProfileName, Is.EqualTo("Tractor"));
    }

    [Test]
    public void RenameVehicleProfile_ThatCantBePutBack_FollowsTheProfileToItsNewName()
    {
        // Sourcery on fork #513: the AutoSteer file's move failed and so did the rename back; the
        // service said "not renamed" with the profile under the new name and the active pointer on
        // the old one. The app follows the profile, and the message says where the AutoSteer file is.
        File.WriteAllText(Path.Combine(_vehiclesDir, "Tractor.json"), "{\"formatVersion\":2}");
        File.WriteAllText(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json"), "{\"ProportionalGain\":77}");
        Directory.CreateDirectory(Path.Combine(_vehiclesDir, "Puma.AutoSteer.json"));
        var profiles = Substitute.For<IVehicleProfileService>();
        profiles.VehiclesDirectory.Returns(_vehiclesDir);
        profiles.Rename("Tractor", "Puma").Returns(_ =>
        {
            File.Move(Path.Combine(_vehiclesDir, "Tractor.json"), Path.Combine(_vehiclesDir, "Puma.json"));
            return true;
        });
        profiles.Rename("Puma", "Tractor").Returns(_ => throw new IOException("the disk refused it"));
        var config = new ConfigurationService(profiles, _toolService, _settingsService, new ConfigurationStore());
        config.Store.ActiveVehicleProfileName = "Tractor";
        _settings.LastUsedVehicleProfile = "Tractor";
        VehicleProfileRename? told = null;
        config.VehicleProfileRenamed += (_, r) => told = r;

        var ex = Assert.Throws<IOException>(() => config.RenameVehicleProfile("Tractor", "Puma"));

        Assert.That(ex!.Message, Does.Contain("now 'Puma'").And.Contain("still in 'Tractor.AutoSteer.json'"));
        Assert.That(config.Store.ActiveVehicleProfileName, Is.EqualTo("Puma"), "the pointer names the file there is");
        Assert.That(_settings.LastUsedVehicleProfile, Is.EqualTo("Puma"));
        Assert.That(told, Is.Not.Null, "the calibration history follows it too");
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json")), Is.True, "left where it was, not lost");
    }

    [TestCase("Puma.AutoSteer")]
    [TestCase("Sub/../Puma")]
    [TestCase("Puma ")]
    public void RenameVehicleProfile_ToANameAProfileCantHave_IsRefused(string newName)
    {
        // Sourcery on fork #513: only the folder was looked at, so "Sub/../Puma" (its path ends in the
        // folder) and "Puma.AutoSteer" (Puma's own AutoSteer file's name) were taken.
        WriteVehicleFile("Tractor");
        File.WriteAllText(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json"), "{\"ProportionalGain\":77}");

        Assert.That(_configService.RenameVehicleProfile("Tractor", newName), Is.False);

        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.json")), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Tractor.AutoSteer.json")), Is.True);
        Assert.That(Directory.GetFiles(_vehiclesDir), Has.Length.EqualTo(2), "nothing else written");
    }

    [Test]
    public void RenameVehicleProfile_ByLetterCaseAlone_WithNoAutoSteerFile_DoesNotTakeADeletedProfilesOne()
    {
        // Sourcery on fork #513: on a disk that tells case apart, "PUMA.AutoSteer.json" left by a
        // deleted profile PUMA is another file than puma's, and a case-only rename kept it.
        string probe = Path.Combine(_vehiclesDir, "case-probe");
        File.WriteAllText(probe, "");
        bool tellsCaseApart = !File.Exists(Path.Combine(_vehiclesDir, "CASE-PROBE"));
        File.Delete(probe);
        Assume.That(tellsCaseApart, "only a disk that tells case apart can hold both files");
        WriteVehicleFile("puma");
        File.WriteAllText(Path.Combine(_vehiclesDir, "PUMA.AutoSteer.json"), "{\"ProportionalGain\":99}");

        Assert.That(_configService.RenameVehicleProfile("puma", "PUMA"), Is.True);

        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "PUMA.json")), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "PUMA.AutoSteer.json")), Is.False, "the deleted profile's settings are not the renamed one's");
    }

    [Test]
    public void RenameVehicleProfile_OntoADeletedVehiclesName_DoesNotTakeItsAutoSteerSettings()
    {
        // A deleted vehicle's AutoSteer file stays behind (DeleteVehicleProfile removes the .json only).
        var store = _configService.Store;
        store.ActiveVehicleProfileName = "Old Puma";
        store.AutoSteer.WasOffset = 999;
        _configService.SaveProfiles("Old Puma", "Tool");
        store.ActiveVehicleProfileName = "Tractor";
        store.AutoSteer.ResetToDefaults();
        _configService.SaveProfiles("Tractor", "Tool");
        Assert.That(_configService.DeleteVehicleProfile("Old Puma"), Is.True);
        Assert.That(File.Exists(Path.Combine(_vehiclesDir, "Old Puma.AutoSteer.json")), Is.True, "left behind by the delete");

        // The renamed vehicle's own file takes the place of the stray one.
        store.AutoSteer.WasOffset = 12;
        _configService.SaveProfiles("Tractor", "Tool");
        Assert.That(_configService.RenameVehicleProfile("Tractor", "Old Puma"), Is.True);
        store.AutoSteer.ResetToDefaults();
        Assert.That(_configService.LoadProfiles("Old Puma", "Tool"), Is.True);
        Assert.That(store.AutoSteer.WasOffset, Is.EqualTo(12));

        // A vehicle with no AutoSteer file of its own loads the defaults after the rename, as before it.
        store.ActiveVehicleProfileName = "Spare";
        _configService.SaveProfiles("Spare", "Tool");
        File.Delete(Path.Combine(_vehiclesDir, "Spare.AutoSteer.json"));
        store.ActiveVehicleProfileName = "Other";
        Assert.That(_configService.DeleteVehicleProfile("Old Puma"), Is.True);
        Assert.That(_configService.RenameVehicleProfile("Spare", "Old Puma"), Is.True);
        store.AutoSteer.WasOffset = 55;
        Assert.That(_configService.LoadProfiles("Old Puma", "Tool"), Is.True);
        Assert.That(store.AutoSteer.WasOffset, Is.EqualTo(new AutoSteerConfig().WasOffset), "the defaults, not the deleted vehicle's 12");
    }

    [Test]
    public void RenameToolProfile_UpdatesActivePointerWhenActive()
    {
        WriteToolFile("OldTool");
        _configService.Store.ActiveToolProfileName = "OldTool";
        _settings.LastUsedToolProfile = "OldTool";

        Assert.That(_configService.RenameToolProfile("OldTool", "NewTool"), Is.True);
        Assert.That(_configService.Store.ActiveToolProfileName, Is.EqualTo("NewTool"));
        Assert.That(_settings.LastUsedToolProfile, Is.EqualTo("NewTool"));
    }

    private void WriteVehicleFile(string name)
        => File.WriteAllText(Path.Combine(_vehiclesDir, $"{name}.json"), "{\"formatVersion\":2}");

    private void WriteToolFile(string name)
        => File.WriteAllText(Path.Combine(_toolsDir, $"{name}.json"), "{\"formatVersion\":2}");

    private sealed class TestVehicleProfileService : VehicleProfileService
    {
        public TestVehicleProfileService(string dir)
            : base(NullLogger<VehicleProfileService>.Instance, dir) { }
    }

    private sealed class TestToolProfileService : ToolProfileService
    {
        public TestToolProfileService(string dir)
            : base(NullLogger<ToolProfileService>.Instance, dir) { }
    }
}
