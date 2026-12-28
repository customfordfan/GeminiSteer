// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using AgOpenWeb.Models;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Models.Track;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Question = AgOpenWeb.Services.Track.LineNudgeQuestionService;

namespace AgOpenWeb.ViewModels.Tests;

/// <summary>
/// A line chosen with a nudge nobody may have made is asked about (fork only; <c>LineNudgeQuestionService</c>). A
/// tester's line was left 2 passes of his 8 m boom out (-16 m) and saved before the width was kept; his fields copied to
/// a tablet with only the seed drill's profile, it opened with the 2.956 m drill 1.22 m off its passes, told only by a
/// toast, and the field's close saved that nudge as his (Monte, 7 Dec 2026). Now he is asked, once the field is open and
/// no other dialog is shown: remove the nudge, or keep it.
/// </summary>
[TestFixture]
public class LineNudgeQuestionTests
{
    private const double Drill = 2.956;

    private FieldState _field = null!;
    private UIState _ui = null!;
    private ConfigurationStore _store = null!;
    private IGpsPipelineService _pipeline = null!;
    private Question _question = null!;
    private readonly List<(string Title, string Message, string Remove, string Keep, Action OnRemove)> _asked = new();
    private readonly List<string> _notices = new();
    private int _resets;

    [SetUp]
    public void SetUp()
    {
        _field = new FieldState();
        _ui = new UIState();
        _store = Implement(Drill);
        _pipeline = Substitute.For<IGpsPipelineService>();
        _asked.Clear();
        _notices.Clear();
        _resets = 0;
        _question = new Question(_field, _ui, _store, _pipeline, new InlineUiDispatcher(), NullLogger<Question>.Instance);
        _question.Ask += (title, message, remove, keep, onRemove) => _asked.Add((title, message, remove, keep, onRemove));
        _question.Notice += _notices.Add;
        _question.ResetNudge += _ => _resets++;
        _question.Start();
    }

    [TearDown]
    public void TearDown() => _question.Stop();

    private static ConfigurationStore Implement(double widthM, string name = "Drill")
    {
        var store = new ConfigurationStore { NumSections = 1, ActiveToolProfileName = name };
        store.Tool.SetSectionWidth(0, widthM * 100.0); // cm
        store.Tool.Overlap = 0;
        return store;
    }

    private static Track Line(double nudgeDistance, double passWidth = 0, string name = "A+ 16:55") => new()
    {
        Name = name,
        Points = new List<Vec3> { new(0, 0, 0), new(0, 100, 0) },
        NudgeDistance = nudgeDistance,
        PassWidth = passWidth,
    };

    [Test]
    public void A_line_left_two_boom_passes_out_and_opened_with_the_drill_is_asked_about_once_the_field_is_open()
    {
        _ui.IsBusy = true; // the field's open steps choose its line
        var line = Line(-16);
        Assert.That(Question.NudgeNobodyMayHaveMade(line, Drill), Is.EqualTo(-1.22).Within(1e-9));
        _field.ActiveTrack = line;
        Assert.That(_asked, Is.Empty, "not while the field opens");

        _ui.IsBusy = false;

        Assert.That(_asked, Has.Count.EqualTo(1));
        var (title, message, remove, keep, _) = _asked[0];
        Assert.That(title, Is.EqualTo("Nudge on line A+ 16:55"));
        Assert.That(message, Does.Contain("Drill (2.96 m)").And.Contain("122 cm is left over"));
        Assert.That((remove, keep), Is.EqualTo(("Remove the nudge", "Keep it")));
    }

    [Test]
    public void Asked_the_line_keeps_the_width_in_use_so_kept_it_is_not_asked_again_whichever_line_is_saved()
    {
        // Sourcery on fork #649: kept, and another line chosen before the save (which writes the active line's width
        // only), it had no width and was asked about again at the next open.
        var line = Line(-16);
        _field.ActiveTrack = line;

        Assert.That(line.PassWidth, Is.EqualTo(Drill).Within(1e-9), "the width in use, as a save keeps it");
        Assert.That(line.Nudge, Is.EqualTo(-1.22).Within(1e-9));
        Assert.That(line.NudgeDistance, Is.EqualTo(-16).Within(1e-9), "the same number: pass -5 and the nudge");
        var (pass, nudge) = TrackPassPosition.Read(line, Drill);
        Assert.That(pass, Is.EqualTo(-5));
        Assert.That(nudge, Is.EqualTo(-1.22).Within(1e-9));
        Assert.That(Question.NudgeNobodyMayHaveMade(line, Drill), Is.Null, "kept: not a nudge nobody made now");

        _field.ActiveTrack = Line(0, name: "Other");
        _field.ActiveTrack = line;
        Assert.That(_asked, Has.Count.EqualTo(1));
    }

    [Test]
    public void Remove_resets_the_nudge_and_keep_changes_nothing()
    {
        _field.ActiveTrack = Line(-16);
        Assert.That(_resets, Is.EqualTo(0), "keep (or a tap beside the dialog) runs nothing");

        _asked[0].OnRemove();

        Assert.That(_resets, Is.EqualTo(1));
        Assert.That(_notices, Is.Empty);
    }

    [Test]
    public void It_waits_for_another_dialog_to_close_and_never_takes_its_place()
    {
        _ui.ShowDialog(DialogType.Tracks); // the line chosen from the tracks list
        _field.ActiveTrack = Line(-16);
        Assert.That(_asked, Is.Empty);

        _ui.ShowDialog(DialogType.Confirmation); // the headland offered to the implement, say
        Assert.That(_asked, Is.Empty);

        _ui.CloseDialog();
        Assert.That(_asked, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_line_is_asked_about_once_in_a_field_and_again_when_the_field_is_opened_again()
    {
        var line = Line(-16);
        var other = Line(0, name: "Other");
        _field.ActiveTrack = line;
        _field.ActiveTrack = other;
        _field.ActiveTrack = line; // kept, then chosen again
        Assert.That(_asked, Has.Count.EqualTo(1));

        _field.ActiveField = new Field();
        _field.ActiveTrack = Line(-16); // the field's lines are loaded anew
        Assert.That(_asked, Has.Count.EqualTo(2));
    }

    [Test]
    public void Nothing_is_asked_for_a_line_whose_width_is_kept_or_that_fits_the_passes()
    {
        _field.ActiveTrack = Line(-16, passWidth: 8);    // the boom's width kept: its nudge is none
        _field.ActiveTrack = Line(-5 * Drill);           // whole passes of the drill
        _field.ActiveTrack = Line(-5 * Drill + 0.004);   // under what the pass label shows
        _field.ActiveTrack = Line(0);

        Assert.That(_asked, Is.Empty);
        Assert.That(Question.NudgeNobodyMayHaveMade(Line(-16), 0), Is.Null, "no implement set up");
    }

    private void Cycle(bool autoSteer) =>
        _pipeline.CycleCompleted += Raise.Event<Action<GpsCycleResult>>(new GpsCycleResult { IsAutoSteerEngaged = autoSteer });

    [Test]
    public void A_line_chosen_while_AutoSteer_is_on_is_told_and_asked_about_once_AutoSteer_is_off()
    {
        // Sourcery on fork #649: it was marked asked, so it never was, and nothing told the operator.
        _pipeline.IsAutoSteerEngaged.Returns(true);
        var line = Line(-16); // Auto Track, or the tracks list, chose it while steering
        _field.ActiveTrack = line;
        Assert.That(_asked, Is.Empty, "not over the map while it steers");
        Assert.That(_notices, Is.EqualTo(new[]
            { "Line A+ 16:55 may have a nudge nobody made (122 cm): you will be asked about it once AutoSteer is off." }));
        Assert.That(line.PassWidth, Is.EqualTo(0), "nothing changed on it");

        _ui.ShowDialog(DialogType.Tracks); // other looks while it still steers: told once
        _ui.CloseDialog();
        Cycle(autoSteer: true);
        Assert.That(_asked, Is.Empty);
        Assert.That(_notices, Has.Count.EqualTo(1));

        _pipeline.IsAutoSteerEngaged.Returns(false);
        Cycle(autoSteer: false);
        Cycle(autoSteer: false);

        Assert.That(_asked, Has.Count.EqualTo(1), "asked once, at the first cycle with AutoSteer off");
        Assert.That(_asked[0].Title, Is.EqualTo("Nudge on line A+ 16:55"));
    }

    [Test]
    public void A_line_waiting_for_AutoSteer_off_and_left_for_another_is_not_asked_about()
    {
        _pipeline.IsAutoSteerEngaged.Returns(true);
        _field.ActiveTrack = Line(-16);
        _field.ActiveTrack = Line(0, name: "Other");
        _pipeline.IsAutoSteerEngaged.Returns(false);
        Cycle(autoSteer: false);
        Assert.That(_asked, Is.Empty);
    }

    [Test]
    public void An_answer_given_after_AutoSteer_went_on_removes_nothing()
    {
        _field.ActiveTrack = Line(-16, name: "B");
        _pipeline.IsAutoSteerEngaged.Returns(true); // switched on before the answer
        _asked[0].OnRemove();

        Assert.That(_resets, Is.EqualTo(0));
        Assert.That(_notices, Has.Count.EqualTo(1));
        Assert.That(_notices[0], Does.StartWith("AutoSteer is on: the nudge on line B is kept"));
    }

    [Test]
    public void An_answer_given_after_another_line_was_chosen_removes_nothing()
    {
        _field.ActiveTrack = Line(-16);
        _field.ActiveTrack = Line(0, name: "Other");

        _asked[0].OnRemove();

        Assert.That(_resets, Is.EqualTo(0));
    }

    [Test]
    public void Stopped_it_asks_nothing()
    {
        _pipeline.IsAutoSteerEngaged.Returns(true);
        _field.ActiveTrack = Line(-16);
        _question.Stop();
        _pipeline.IsAutoSteerEngaged.Returns(false);
        Cycle(autoSteer: false);
        _field.ActiveTrack = Line(-16, name: "B");
        Assert.That(_asked, Is.Empty);
    }

    [Test]
    public void An_answer_given_after_the_service_stopped_does_nothing()
    {
        _field.ActiveTrack = Line(-16);
        _question.Stop(); // the backend stopping with the dialog open

        _asked[0].OnRemove();

        Assert.That(_resets, Is.EqualTo(0));
        Assert.That(_notices, Is.Empty);
    }

    [Test]
    public void Imperial_units_say_feet_and_inches()
    {
        _store.IsMetric = false;
        _store.ActiveToolProfileName = "";
        _field.ActiveTrack = Line(-16);
        Assert.That(_asked[0].Message, Does.Contain("passes of 9.7 ft: 48 in is left over"));

        _field.ActiveTrack = Line(-5 * Drill + 0.006, name: "B"); // under an inch: in tenths, never "0 in"
        Assert.That(_asked[1].Message, Does.Contain(": 0.2 in is left over"));
    }

    [Test]
    public void The_smallest_nudge_asked_about_reads_1_cm()
    {
        _field.ActiveTrack = Line(-5 * Drill - 0.0051); // just over the 5 mm the pass label shows
        Assert.That(_asked[0].Message, Does.Contain(": 1 cm is left over"));
    }
}

/// <summary>
/// The question through the view model, joined as the backend joins it (<c>WebBackend.StartServices</c>): asked in its
/// confirmation dialog, the nudge removed by its own reset (the AB line options' button).
/// </summary>
[TestFixture, NonParallelizable] // the static configuration store's implement
public class LineNudgeQuestionViewModelTests
{
    private int _sections;
    private double _section0, _overlap;

    [SetUp]
    public void SetUp()
    {
        var config = ConfigurationStore.Instance;
        _sections = config.NumSections;
        _section0 = config.Tool.GetSectionWidth(0);
        _overlap = config.Tool.Overlap;
        config.NumSections = 1;
        config.Tool.SetSectionWidth(0, 295.6); // the drill, cm
        config.Tool.Overlap = 0;
    }

    [TearDown]
    public void TearDown()
    {
        var config = ConfigurationStore.Instance;
        config.NumSections = _sections;
        config.Tool.SetSectionWidth(0, _section0);
        config.Tool.Overlap = _overlap;
    }

    private static (MainViewModel Vm, MainViewModelBuilder Builder, Question Question) Joined()
    {
        var builder = new MainViewModelBuilder();
        var vm = builder.Build();
        var question = new Question(vm.State.Field, vm.State.UI, ConfigurationStore.Instance, builder.GpsPipelineService,
            new InlineUiDispatcher(), NullLogger<Question>.Instance);
        question.Ask += vm.ShowConfirmationDialog;
        question.Notice += vm.ReportFailure;
        question.ResetNudge += vm.ResetNudgeCommand!.Execute;
        question.Start();
        return (vm, builder, question);
    }

    private static Track Line() => new()
    {
        Name = "A+ 16:55",
        Points = new List<Vec3> { new(0, 0, 0), new(0, 100, 0) },
        NudgeDistance = -16, // two passes of an 8 m boom, saved before the width was kept
    };

    [Test]
    public void Remove_the_nudge_resets_it_as_the_AB_line_options_do()
    {
        var (vm, builder, question) = Joined();
        var line = Line();

        vm.SelectedTrack = line;

        Assert.That(vm.State.UI.ActiveDialog, Is.EqualTo(DialogType.Confirmation));
        Assert.That(vm.ConfirmationDialogTitle, Is.EqualTo("Nudge on line A+ 16:55"));
        Assert.That(vm.ConfirmationDialogConfirmLabel, Is.EqualTo("Remove the nudge"));
        builder.Intents.Drain(); // what the choice itself asked for

        vm.ConfirmConfirmationDialogCommand!.Execute(null);

        Assert.That(vm.State.UI.ActiveDialog, Is.EqualTo(DialogType.None));
        Assert.That(builder.Intents.Drain().GuidanceResetNudge, Is.True, "the cycle's nudge goes to 0");
        Assert.That(line.NudgeDistance, Is.EqualTo(0), "and the line's");
        question.Stop();
    }

    [Test]
    public void Keep_it_leaves_the_line_as_it_was()
    {
        var (vm, builder, question) = Joined();
        var line = Line();
        vm.SelectedTrack = line;
        builder.Intents.Drain();

        vm.CancelConfirmationDialogCommand!.Execute(null);

        Assert.That(vm.State.UI.ActiveDialog, Is.EqualTo(DialogType.None));
        Assert.That(builder.Intents.Drain().GuidanceResetNudge, Is.False);
        Assert.That(line.NudgeDistance, Is.EqualTo(-16).Within(1e-9), "the same number");
        Assert.That(line.PassWidth, Is.EqualTo(2.956).Within(1e-9), "kept as the operator's, with the width in use");
        Assert.That(line.Nudge, Is.EqualTo(-1.22).Within(1e-9));
        question.Stop();
    }
}
