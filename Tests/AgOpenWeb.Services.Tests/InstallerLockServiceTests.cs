// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using AgOpenWeb.Models;
using AgOpenWeb.Services.InstallerLock;
using AgOpenWeb.Services.Interfaces;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// The installer lock (<see cref="InstallerLockService"/>, fork only; Derek, an installer: "the amount of people that
/// press the steer wizard after a well setup system and reset everything", 19 Dec 2026): a PIN set locks the parts
/// chosen, their doors are refused and what runs behind them is not, the PIN opens it for 30 minutes after the last use,
/// wrong PINs make the next try wait, it locks again at every start, and the PIN is never in the file or the log.
/// </summary>
[TestFixture]
public class InstallerLockServiceTests
{
    private string _folder = null!;
    private long _now;
    private List<string> _log = null!;
    private InstallerLockService _lock = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "installerlock_" + Guid.NewGuid().ToString("N"));
        _now = 1_000_000;
        _log = new List<string>();
        _lock = New();
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    // A service on this folder and clock, its file read as at a start.
    private InstallerLockService New()
    {
        var host = new Host();
        var service = new InstallerLockService(host, new Logs(_log), _folder, () => _now);
        service.Start();
        host.RunAll();
        return service;
    }

    private const string WizardRefused = "Locked by the installer: Steer Wizard. Unlock it in File › Installer Lock.";

    [Test]
    public void With_no_PIN_nothing_is_locked_and_the_parts_by_definition_are_ticked()
    {
        var v = _lock.ViewAt();
        Assert.Multiple(() =>
        {
            Assert.That(v.PinSet, Is.False);
            Assert.That(v.Locked, Is.False);
            Assert.That(v.Items, Is.EqualTo(Models.InstallerLock.ByDefinition));
            Assert.That(_lock.Refusal("wizard.open", ""), Is.Null);
            Assert.That(_lock.Refusal("config.set", "autosteer.ackermann:90"), Is.Null);
            Assert.That(_lock.Describe(), Is.EqualTo("no PIN"));
            Assert.That(File.Exists(_lock.FilePath), Is.False, "nothing written until the installer chooses");
        });
    }

    [Test]
    public void A_PIN_set_opens_it_for_30_minutes_then_the_doors_are_refused_and_what_runs_behind_them_is_not()
    {
        Assert.That(_lock.Command("lock.setPin", "2468"), Does.StartWith("PIN set."));
        Assert.Multiple(() =>
        {
            Assert.That(_lock.ViewAt().PinSet, Is.True);
            Assert.That(_lock.ViewAt().Locked, Is.False, "the installer who set it carries on");
            Assert.That(_lock.ViewAt().RelockSeconds, Is.EqualTo(1800f).Within(0.01f));
            Assert.That(_lock.Refusal("wizard.open", ""), Is.Null);
        });

        _now += 30 * 60_000 + 1;   // 30 minutes after the last use
        Assert.Multiple(() =>
        {
            Assert.That(_lock.ViewAt().Locked, Is.True);
            Assert.That(float.IsNaN(_lock.ViewAt().RelockSeconds), Is.True);
            Assert.That(_lock.Refusal("wizard.open", ""), Is.EqualTo(WizardRefused));
            Assert.That(_lock.Refusal("config.set", "autosteer.maxSteerAngle:40"), Does.Contain("AutoSteer Configuration"));
            Assert.That(_lock.Refusal("roll.zeroCalibrate", ""), Does.Contain("Roll Correction"));
            Assert.That(_lock.Refusal("app.resetSettings", ""), Does.Contain("Reset All Settings"));
            // behind a door: still taken, so a run already going can always be stopped
            Assert.That(_lock.Refusal("wizard.cancel", ""), Is.Null);
            Assert.That(_lock.Refusal("linetune.stop", ""), Is.Null);
            Assert.That(_lock.Refusal("autosteer.freedrive.toggle", ""), Is.Null);
            Assert.That(_lock.Refusal("roll.turnRound", "close"), Is.Null);
            // the parts not ticked, and driving, are never refused
            Assert.That(_lock.Refusal("config.set", "tool.offset:0.5"), Is.Null);
            Assert.That(_lock.Refusal("profile.new", "vehicle|X"), Is.Null);
            Assert.That(_lock.Refusal("autosteer.toggle", ""), Is.Null);
            Assert.That(_lock.Refusal("config.set", "autosteer.lightbarEnabled:0"), Is.Null);
            Assert.That(_lock.Describe(), Is.EqualTo("locked, locks steerWizard, autoSteer, roll, resets"));
        });
    }

    [Test]
    public void Each_use_of_a_part_while_open_keeps_it_open_30_minutes_more()
    {
        _lock.Command("lock.setPin", "2468");
        for (int i = 0; i < 5; i++)
        {
            _now += 20 * 60_000;
            Assert.That(_lock.Refusal("config.set", "autosteer.proportionalGain:10"), Is.Null, "used " + i);
        }
        Assert.That(_lock.ViewAt().Locked, Is.False, "100 minutes of work on the steering, never more than 20 apart");
        _now += 20 * 60_000;
        Assert.That(_lock.Refusal("track.select", "0"), Is.Null);
        _now += 11 * 60_000;
        Assert.That(_lock.ViewAt().Locked, Is.True, "a command of no part locked renews nothing");
    }

    [Test]
    public void The_PIN_unlocks_and_Lock_Now_locks_again()
    {
        _lock.Command("lock.setPin", "2468");
        Assert.That(_lock.Command("lock.lock", ""), Is.EqualTo("Locked."));
        Assert.That(_lock.Refusal("wizard.open", ""), Is.EqualTo(WizardRefused));

        Assert.That(_lock.Command("lock.unlock", "1357"), Is.EqualTo("Wrong PIN."));
        Assert.That(_lock.ViewAt().Locked, Is.True);
        Assert.That(_lock.Command("lock.unlock", "2468"), Is.EqualTo("Unlocked for 30 minutes."));
        Assert.Multiple(() =>
        {
            Assert.That(_lock.ViewAt().Locked, Is.False);
            Assert.That(_lock.Refusal("wizard.open", ""), Is.Null);
            Assert.That(_lock.Describe(), Is.EqualTo("open, locks steerWizard, autoSteer, roll, resets"));
        });
    }

    [Test]
    public void Five_wrong_PINs_make_the_next_try_wait_a_minute_even_with_the_right_one()
    {
        _lock.Command("lock.setPin", "2468");
        _lock.Command("lock.lock", "");
        for (int i = 0; i < 4; i++) Assert.That(_lock.Command("lock.unlock", "0000"), Is.EqualTo("Wrong PIN."));
        Assert.That(_lock.Command("lock.unlock", "0000"), Is.EqualTo("Wrong PIN. Wait 60 s before trying again."));
        Assert.Multiple(() =>
        {
            Assert.That(_lock.ViewAt().Waiting, Is.True);
            Assert.That(_lock.ViewAt().WaitSeconds, Is.EqualTo(60f).Within(0.01f));
            Assert.That(_lock.Command("lock.unlock", "2468"), Is.EqualTo("Wait 60 s before trying again."));
            Assert.That(_lock.ViewAt().Locked, Is.True, "the right PIN during the wait does not open it");
        });

        _now += 60_000;
        Assert.That(_lock.Command("lock.unlock", "0000"), Is.EqualTo("Wrong PIN. Wait 60 s before trying again."),
            "each wrong one after the fifth waits again");
        _now += 60_000;
        Assert.That(_lock.Command("lock.unlock", "2468"), Is.EqualTo("Unlocked for 30 minutes."));
        _lock.Command("lock.lock", "");
        Assert.That(_lock.Command("lock.unlock", "0000"), Is.EqualTo("Wrong PIN."), "the count starts again after the right one");
    }

    [Test]
    public void Locked_the_choice_and_the_PIN_can_only_be_changed_after_the_PIN()
    {
        _lock.Command("lock.setPin", "2468");
        _lock.Command("lock.lock", "");
        Assert.Multiple(() =>
        {
            Assert.That(_lock.Command("lock.items", "tool|1"), Is.EqualTo("Unlock with the PIN first."));
            Assert.That(_lock.Command("lock.setPin", "1111"), Is.EqualTo("Unlock with the PIN first."));
            Assert.That(_lock.Command("lock.removePin", ""), Is.EqualTo("Unlock with the PIN first."));
            Assert.That(_lock.ViewAt().Items, Is.EqualTo(Models.InstallerLock.ByDefinition));
        });

        _lock.Command("lock.unlock", "2468");
        Assert.That(_lock.Command("lock.items", "tool|1"), Is.Null);
        Assert.That(_lock.Command("lock.items", "steerWizard|0"), Is.Null);
        Assert.That(_lock.Command("lock.setPin", "1111"), Is.EqualTo("PIN changed."));
        _lock.Command("lock.lock", "");
        Assert.Multiple(() =>
        {
            Assert.That(_lock.Refusal("wizard.open", ""), Is.Null, "the steer wizard no longer ticked");
            Assert.That(_lock.Refusal("config.set", "uturn.radius:8"), Does.Contain("Tool Configuration"));
            Assert.That(_lock.Command("lock.unlock", "2468"), Is.EqualTo("Wrong PIN."), "the old PIN no longer opens it");
            Assert.That(_lock.Command("lock.unlock", "1111"), Is.EqualTo("Unlocked for 30 minutes."));
        });
    }

    [Test]
    public void A_PIN_that_is_not_4_to_8_digits_is_refused()
    {
        Assert.Multiple(() =>
        {
            Assert.That(_lock.Command("lock.setPin", "123"), Is.EqualTo("The PIN must be 4 to 8 digits."));
            Assert.That(_lock.Command("lock.setPin", "abcd"), Is.EqualTo("The PIN must be 4 to 8 digits."));
            Assert.That(_lock.ViewAt().PinSet, Is.False);
        });
    }

    [Test]
    public void The_PIN_removed_unlocks_everything()
    {
        _lock.Command("lock.setPin", "2468");
        Assert.That(_lock.Command("lock.removePin", ""), Is.EqualTo("PIN removed: nothing is locked."));
        Assert.Multiple(() =>
        {
            Assert.That(_lock.ViewAt().PinSet, Is.False);
            Assert.That(_lock.Refusal("wizard.open", ""), Is.Null);
            Assert.That(New().ViewAt().PinSet, Is.False, "nor at the next start");
        });
    }

    [Test]
    public void A_PIN_set_is_locked_again_at_the_next_start_with_the_parts_chosen()
    {
        _lock.Command("lock.setPin", "2468");
        _lock.Command("lock.items", "vehicle|1");
        var next = New();
        Assert.Multiple(() =>
        {
            Assert.That(next.ViewAt().PinSet, Is.True);
            Assert.That(next.ViewAt().Locked, Is.True, "locked at the start, not open for what was left of the 30 minutes");
            Assert.That(next.ViewAt().Items, Is.EqualTo(Models.InstallerLock.ByDefinition | InstallerLockItem.Vehicle));
            Assert.That(next.Refusal("profile.configureVehicle", "Puma"), Does.Contain("Vehicle Configuration"));
            Assert.That(next.Command("lock.unlock", "2468"), Is.EqualTo("Unlocked for 30 minutes."), "the PIN read back");
        });
    }

    [Test]
    public void The_PIN_is_never_in_the_file_or_the_log()
    {
        _lock.Command("lock.setPin", "86420");
        _lock.Command("lock.lock", "");
        _lock.Command("lock.unlock", "97531");
        _lock.Command("lock.unlock", "86420");
        var text = File.ReadAllText(_lock.FilePath);
        var root = JsonNode.Parse(text)!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Not.Contain("86420"));
            Assert.That(text, Does.Not.Contain("97531"));
            Assert.That((string?)root["format"], Is.EqualTo("agopenweb-installer-lock"));
            Assert.That((int?)root["version"], Is.EqualTo(1));
            Assert.That(root["pin"]!["hash"], Is.Not.Null, "a salted hash");
            Assert.That(_log, Is.Not.Empty);
            foreach (var line in _log)
            {
                Assert.That(line, Does.Not.Contain("86420"), line);
                Assert.That(line, Does.Not.Contain("97531"), line);
            }
        });
    }

    [Test]
    public void A_file_that_does_not_read_is_no_PIN_said_in_the_log_and_a_part_of_a_later_build_is_kept()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, InstallerLockService.FileName), "{ not json");
        var broken = New();
        Assert.Multiple(() =>
        {
            Assert.That(broken.ViewAt().PinSet, Is.False, "a fault never locks an installer out");
            Assert.That(_log.Any(l => l.Contains("was not read")), Is.True);
        });

        File.WriteAllText(Path.Combine(_folder, InstallerLockService.FileName),
            """{ "format": "agopenweb-installer-lock", "version": 1, "locks": ["roll", "aLaterPart"] }""");
        var later = New();
        Assert.That(later.ViewAt().Items, Is.EqualTo(InstallerLockItem.Roll));
        later.Command("lock.items", "tool|1");
        var keys = JsonNode.Parse(File.ReadAllText(later.FilePath))!["locks"]!.AsArray().Select(k => (string?)k).ToList();
        Assert.That(keys, Is.EqualTo(new[] { "roll", "tool", "aLaterPart" }), "a later build's part is kept when written");
    }

    [Test]
    public void A_refusal_is_written_to_the_log_at_most_once_in_10_s_for_each_part()
    {
        _lock.Command("lock.setPin", "2468");
        _lock.Command("lock.lock", "");
        _log.Clear();
        for (int i = 0; i < 5; i++) _lock.Refusal("wizard.open", "");
        _now += 10_000;
        _lock.Refusal("wizard.open", "");
        Assert.That(_log.Count(l => l.Contains("Refused wizard.open")), Is.EqualTo(2));
    }

    [Test]
    public void The_service_states_its_thread_and_checks_it()
    {
        var host = new Host { Access = false };
        var off = new InstallerLockService(host, null, _folder, () => _now);
#if DEBUG
        Assert.Throws<InvalidOperationException>(() => off.Command("lock.setPin", "2468"));
#else
        Assert.Pass("the check runs in debug builds");
#endif
    }

    // A host loop that is this thread (Access) and runs what it is handed when told.
    private sealed class Host : IUiDispatcher
    {
        private readonly Queue<Action> _waiting = new();
        public bool Access { get; set; } = true;
        public bool CheckAccess() => Access;
        public void Post(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default) => _waiting.Enqueue(action);
        public Task InvokeAsync(Action action, UiDispatcherPriority priority = UiDispatcherPriority.Default)
        {
            _waiting.Enqueue(action);
            return Task.CompletedTask;
        }
        public void RunAll()
        {
            while (_waiting.TryDequeue(out var a)) a();
        }
    }

    private sealed class Logs(List<string> into) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new Lines(into);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class Lines(List<string> into) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => into.Add(formatter(state, exception));
    }
}
