// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using AgOpenWeb.Models;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// The installer lock's rule (fork only; File › Installer Lock): the parts it can hold, which command belongs to which
/// part and whether it is a door (refused while locked) or only works behind one (taken, so nothing is left running
/// that can't be stopped), and what a PIN is.
/// </summary>
[TestFixture]
public class InstallerLockTests
{
    [Test]
    public void Every_part_has_a_bit_and_a_key_of_its_own()
    {
        var bits = Enum.GetValues<InstallerLockItem>().Where(x => x != InstallerLockItem.None).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(InstallerLock.All.Select(x => x.Item), Is.EquivalentTo(bits), "every part listed once");
            Assert.That(InstallerLock.All.Select(x => x.Key).Distinct().Count(), Is.EqualTo(InstallerLock.All.Count));
            foreach (var b in bits) Assert.That(((uint)b & ((uint)b - 1)) == 0, Is.True, b + " is one bit");
            Assert.That(InstallerLock.Known, Is.EqualTo(bits.Aggregate(InstallerLockItem.None, (a, x) => a | x)));
            foreach (var x in InstallerLock.All) Assert.That(x.Name, Is.Not.Empty, x.Key);
        });
    }

    [Test]
    public void By_definition_it_locks_the_steer_wizard_the_AutoSteer_settings_the_roll_and_the_resets()
    {
        // What Derek asked for (the steer wizard pressed on a well set up tractor) and what undoes a setup in one press.
        Assert.That(InstallerLock.ByDefinition, Is.EqualTo(InstallerLockItem.SteerWizard | InstallerLockItem.AutoSteer
            | InstallerLockItem.Roll | InstallerLockItem.Resets));
    }

    [TestCase("wizard.open", "", InstallerLockItem.SteerWizard, true)]
    [TestCase("wizard.next", "", InstallerLockItem.SteerWizard, false)]
    [TestCase("wizard.cancel", "", InstallerLockItem.SteerWizard, false)]
    [TestCase("config.set", "autosteer.ackermann:90", InstallerLockItem.AutoSteer, true)]
    [TestCase("config.set", "autosteer.wasOffset:12", InstallerLockItem.AutoSteer, true)]
    [TestCase("autosteer.zeroWas", "", InstallerLockItem.AutoSteer, true)]
    [TestCase("autosteer.sendSave", "", InstallerLockItem.AutoSteer, true)]
    [TestCase("smartwas.apply", "", InstallerLockItem.AutoSteer, true)]
    [TestCase("smartwas.stop", "", InstallerLockItem.AutoSteer, false)]
    [TestCase("linetune.start", "", InstallerLockItem.AutoSteer, true)]
    [TestCase("linetune.stop", "", InstallerLockItem.AutoSteer, false)]
    [TestCase("autosteer.freedrive.toggle", "", InstallerLockItem.AutoSteer, false)]
    [TestCase("config.set", "roll.rollZero:1.2", InstallerLockItem.Roll, true)]
    [TestCase("roll.zeroCalibrate", "", InstallerLockItem.Roll, true)]
    [TestCase("roll.turnRound", "start", InstallerLockItem.Roll, true)]
    [TestCase("roll.turnRound", "second", InstallerLockItem.Roll, true)]
    [TestCase("roll.turnRound", "watch", InstallerLockItem.Roll, false)]
    [TestCase("roll.turnRound", "close", InstallerLockItem.Roll, false)]
    [TestCase("roll.turnRound", "cancel", InstallerLockItem.Roll, false)]
    [TestCase("app.resetSettings", "", InstallerLockItem.Resets, true)]
    [TestCase("profile.reset", "vehicle", InstallerLockItem.Resets, true)]
    [TestCase("config.set", "vehicle.wheelbase:2.7", InstallerLockItem.Vehicle, true)]
    [TestCase("config.set", "gps.rtkHold:0", InstallerLockItem.Vehicle, true)]
    [TestCase("profile.configureVehicle", "Puma", InstallerLockItem.Vehicle, true)]
    [TestCase("config.set", "tool.offset:0.5", InstallerLockItem.Tool, true)]
    [TestCase("config.set", "uturn.radius:8", InstallerLockItem.Tool, true)]
    [TestCase("config.set", "machine.raiseTime:2", InstallerLockItem.Tool, true)]
    [TestCase("profile.configureTool", "Drill", InstallerLockItem.Tool, true)]
    [TestCase("profile.new", "vehicle|New", InstallerLockItem.Profiles, true)]
    [TestCase("profile.rename", "", InstallerLockItem.Profiles, true)]
    [TestCase("profile.delete", "", InstallerLockItem.Profiles, true)]
    [TestCase("extras.set", "diagLine|1", InstallerLockItem.ForkPages, true)]
    [TestCase("buttons.hide", "flags|1", InstallerLockItem.ForkPages, true)]
    [TestCase("buttons.quick", "driveAB|1", InstallerLockItem.ForkPages, true)]
    public void A_command_belongs_to_its_part(string cmd, string arg, InstallerLockItem item, bool door)
    {
        Assert.That(InstallerLock.Owner(cmd, arg), Is.EqualTo((item, door)));
    }

    [TestCase("autosteer.toggle", "")]
    [TestCase("section.master", "")]
    [TestCase("track.select", "0")]
    [TestCase("profile.load", "vehicle|Puma")]
    [TestCase("lock.unlock", "1234")]
    [TestCase("config.set", "display.dayMode:1")]
    [TestCase("config.set", "conn.ntripEnabled:1")]
    [TestCase("config.set", "autosteer.lightbarEnabled:0")]
    [TestCase("config.set", "autosteer.nudgeDistance:5")]
    [TestCase("config.set", "autosteer.xteFilterMinCm:1.5")]
    public void Driving_and_working_are_never_the_lock_s(string cmd, string arg)
    {
        // AutoSteer on and off, the sections, the lines, a profile loaded and the screen's own settings stay with the
        // operator; so do the AutoSteer settings shown outside the AutoSteer page (the light bar, the nudge, the filter).
        Assert.That(InstallerLock.Owner(cmd, arg), Is.EqualTo((InstallerLockItem.None, false)));
    }

    [Test]
    public void The_AutoSteer_settings_left_out_are_only_the_screen_s()
    {
        Assert.Multiple(() =>
        {
            foreach (var key in InstallerLock.NotTheSteering)
                Assert.That(key, Does.StartWith("autosteer."), key);
            // none of them goes to the steer module or the guidance
            Assert.That(InstallerLock.NotTheSteering, Does.Not.Contain("autosteer.maxSteerAngle"));
            Assert.That(InstallerLock.NotTheSteering, Does.Not.Contain("autosteer.isStanleyMode"));
        });
    }

    [TestCase("1234", true)]
    [TestCase("12345678", true)]
    [TestCase("123", false)]
    [TestCase("123456789", false)]
    [TestCase("12a4", false)]
    [TestCase(" 1234", false)]
    [TestCase("١٢٣٤", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void A_PIN_is_4_to_8_digits(string? pin, bool good)
    {
        Assert.That(InstallerLock.IsGoodPin(pin), Is.EqualTo(good));
    }

    [Test]
    public void The_keys_go_both_ways_and_a_key_no_part_has_is_left_out()
    {
        var items = InstallerLockItem.Roll | InstallerLockItem.Tool;
        Assert.Multiple(() =>
        {
            Assert.That(InstallerLock.ToKeys(items), Is.EqualTo(new[] { "roll", "tool" }));
            Assert.That(InstallerLock.FromKeys(new[] { "tool", "roll", "aLaterPart" }), Is.EqualTo(items));
            Assert.That(InstallerLock.FromKeys(null), Is.EqualTo(InstallerLockItem.None));
        });
    }
}
