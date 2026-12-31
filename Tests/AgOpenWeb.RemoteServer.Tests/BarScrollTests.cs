// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using NUnit.Framework;

namespace AgOpenWeb.RemoteServer.Tests;

/// <summary>
/// A finger that drags a bar to scroll it presses none of its buttons (<c>js/bar-scroll.js</c>, run in node over a
/// stand-in bar): the buttons act on pointerdown, so a scroll begun on the U-turn button switched the U-turns.
/// </summary>
[TestFixture]
public class BarScrollTests
{
    [Test]
    public void A_drag_on_a_bar_longer_than_the_screen_presses_nothing()
    {
        Assert.That(Run("down(1, 100); move(1, 60); up(1, 60);"), Is.EqualTo("pressed 0"));
        Assert.That(Run("down(1, 100); cancel(); up(1, 100);"), Is.EqualTo("pressed 0"), "taken by the browser for a scroll");
    }

    [Test]
    public void A_tap_on_it_is_the_press_as_the_finger_lifts()
        => Assert.That(Run("down(1, 100); console.log(pressed); move(1, 104); up(1, 104);"), Is.EqualTo("0\npressed 1"));

    [Test]
    public void Two_fingers_press_nothing()
        => Assert.That(Run("down(1, 100); down(2, 160); up(1, 100); up(2, 160);"), Is.EqualTo("pressed 0"));

    [Test]
    public void A_bar_that_fits_the_screen_and_a_mouse_act_at_once()
    {
        Assert.That(Run("bar.scrollHeight = 400; down(1, 100);"), Is.EqualTo("pressed 1"));
        Assert.That(Run("down(1, 100, 'mouse');"), Is.EqualTo("pressed 1"));
    }

    [Test]
    public void AutoSteer_that_is_on_goes_off_at_once_and_goes_on_only_by_a_tap()
    {
        Assert.That(Run("under = '#rn-steer'; tick.op.autoSteer = true; down(1, 100);"), Is.EqualTo("pressed 1"));
        Assert.That(Run("under = '#rn-steer'; down(1, 100); move(1, 40); up(1, 40);"), Is.EqualTo("pressed 0"));
    }

    // The button's own listener is reached when the bar's lets the pointerdown through, or by the one the bar gives it.
    private static string Run(string steps) => PageInNode.Run("""
        const tick = { op: { autoSteer: false } }; let pressed = 0, under = '';
        class PointerEvent { constructor(type, o) { Object.assign(this, o, { type, isTrusted: false }); } }
        const element = () => ({ h: {}, scrollHeight: 700, clientHeight: 400, scrollWidth: 70, clientWidth: 70,
          addEventListener(t, f) { this.h[t] = f; } });
        const bar = element(), others = element();
        const document = { getElementById: id => id === 'rightnav' ? bar : others, querySelector: () => others };
        const button = { closest: s => s === under ? button : null, dispatchEvent: e => fire({ ...e, target: button }) };
        function fire(e) {
          let stopped = false; e.stopImmediatePropagation = () => { stopped = true; };
          bar.h[e.type]?.(e);
          if (!stopped && e.type === 'pointerdown') pressed++;
        }
        const ev = (type, id, y, kind = 'touch') => fire({ type, pointerId: id, pointerType: kind, isTrusted: true, clientX: 20, clientY: y, target: button });
        const down = (id, y, kind) => ev('pointerdown', id, y, kind), move = (id, y) => ev('pointermove', id, y);
        const up = (id, y) => ev('pointerup', id, y), cancel = () => ev('pointercancel', 1, 0);
        """ + PageInNode.Read("js", "bar-scroll.js") + steps + "\nconsole.log('pressed ' + pressed);");
}
