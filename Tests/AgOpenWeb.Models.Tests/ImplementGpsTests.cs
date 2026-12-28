// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text;
using AgOpenWeb.Models.GPS;
using NUnit.Framework;

namespace AgOpenWeb.Models.Tests;

/// <summary>
/// A GPS on a trailed implement (fork only): its sentences read (<see cref="ImplementGpsSentence"/>) and where the
/// implement is worked out from its antenna and the tractor's pin (<see cref="ImplementGpsGeometry"/>). The numbers are
/// a tester's drill: discs 2.55 m behind the pin, the antennas on a rail 3.3 m behind it, 3 m apart, 2.2 m up.
/// </summary>
[TestFixture]
public class ImplementGpsTests
{
    private const double BehindPin = 2.55, Rail = 3.3, Height = 2.2;

    private static byte[] Sentence(string body)
    {
        byte sum = 0;
        foreach (char c in body) sum ^= (byte)c;
        return Encoding.ASCII.GetBytes("$" + body + "*" + sum.ToString("X2", CultureInfo.InvariantCulture) + "\r\n");
    }

    [Test]
    public void A_PANDA_is_read_with_its_time_position_and_the_IMU_in_tenths()
    {
        // 39 deg 07.2345 N, 8 deg 51.6789 W; heading 123.4, roll -2.5 (tenths)
        var ok = ImplementGpsSentence.TryParse(
            Sentence("PANDA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,1234,-25,3,0"), out var f);
        Assert.That(ok, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(f.TimeCentiseconds, Is.EqualTo(10 * 360000 + 15 * 6000 + 3040));
            Assert.That(f.Latitude, Is.EqualTo(39 + 7.2345678 / 60).Within(1e-10));
            Assert.That(f.Longitude, Is.EqualTo(-(8 + 51.6789012 / 60)).Within(1e-10));
            Assert.That(f.FixQuality, Is.EqualTo(4));
            Assert.That(f.Satellites, Is.EqualTo(22));
            Assert.That(f.Age, Is.EqualTo(1.2).Within(1e-9));
            Assert.That(f.SpeedKnots, Is.EqualTo(4.321).Within(1e-9));
            Assert.That(f.Heading, Is.EqualTo(123.4).Within(1e-9));
            Assert.That(f.Roll, Is.EqualTo(-2.5).Within(1e-9));
            Assert.That(f.IsPaogi, Is.False);
            Assert.That(f.HasDualHeading, Is.False);
        });
    }

    [Test]
    public void A_PANDA_with_no_IMU_has_no_heading_and_no_roll()
    {
        Assert.That(ImplementGpsSentence.TryParse(
            Sentence("PANDA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,65535,0,0,0"), out var f), Is.True);
        Assert.That(double.IsNaN(f.Heading) && double.IsNaN(f.Roll), Is.True);
    }

    [Test]
    public void A_PAOGI_carries_the_antennas_heading_and_roll_in_degrees()
    {
        Assert.That(ImplementGpsSentence.TryParse(
            Sentence("PAOGI,235959.90,3907.2345678,N,00851.6789012,W,4,30,0.5,85.1,0.8,3.9,271.35,-1.72,0.4,0.0"), out var f), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(f.IsPaogi && f.HasDualHeading, Is.True);
            Assert.That(f.Heading, Is.EqualTo(271.35).Within(1e-9));
            Assert.That(f.Roll, Is.EqualTo(-1.72).Within(1e-9));
            Assert.That(f.TimeCentiseconds, Is.EqualTo(8_640_000 - 10));
        });
    }

    [Test]
    public void The_boards_WORK_input_is_one_more_field_after_the_yaw_rate()
    {
        const string paogi = "PAOGI,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,271.35,-1.72,0.40,0";
        const string panda = "PANDA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,1234,-25,3,0";
        ImplementWorkInput Work(string body)
        {
            Assert.That(ImplementGpsSentence.TryParse(Sentence(body), out var f), Is.True, body);
            Assert.That(f.FixQuality, Is.EqualTo(4), "the fields before it are read as before: " + body);
            return f.WorkInput;
        }
        Assert.Multiple(() =>
        {
            Assert.That(Work(paogi + ",W1"), Is.EqualTo(ImplementWorkInput.Closed), "W1: closed to ground");
            Assert.That(Work(paogi + ",W0"), Is.EqualTo(ImplementWorkInput.Open), "W0: open");
            Assert.That(Work(panda + ",W1"), Is.EqualTo(ImplementWorkInput.Closed), "a $PANDA carries it too");
            // a firmware from before the field, and the longitude's own "W" (west), are not the input
            Assert.That(Work(paogi), Is.EqualTo(ImplementWorkInput.Unknown), "not sent");
            Assert.That(Work(paogi + ",W"), Is.EqualTo(ImplementWorkInput.Unknown), "a bare W");
            Assert.That(Work(paogi + ",W2"), Is.EqualTo(ImplementWorkInput.Unknown), "neither 0 nor 1");
            Assert.That(Work(paogi + ",X1,W0"), Is.EqualTo(ImplementWorkInput.Open), "named by its letter, not by its place");
            Assert.That(default(ImplementGpsFix).WorkInput, Is.EqualTo(ImplementWorkInput.Unknown), "no fix at all: not known");
        });
    }

    [Test]
    public void A_sentence_with_no_position_is_refused_as_a_fix_and_still_says_the_WORK_input()
    {
        // the board sends its sentences with its receiver seeing no satellites: no antenna on the bench, the sky lost
        const string panda = "PANDA,,,,,,0,00,99.99,,,,65535,0,0,0";
        const string paogi = "PAOGI,101530.40,,N,,W,0,0,,,,,,,,0";
        static ImplementWorkInput? Work(byte[] sentence)
        {
            Assert.That(ImplementGpsSentence.TryParse(sentence, out var f, out var work), Is.False);
            Assert.That(f, Is.EqualTo(default(ImplementGpsFix)), "no fix comes out of it");
            return work;
        }
        var damaged = Sentence(panda + ",W1");
        damaged[3] ^= 1;
        Assert.Multiple(() =>
        {
            Assert.That(Work(Sentence(panda + ",W1")), Is.EqualTo(ImplementWorkInput.Closed));
            Assert.That(Work(Sentence(paogi + ",W0")), Is.EqualTo(ImplementWorkInput.Open));
            Assert.That(Work(Sentence(panda)), Is.EqualTo(ImplementWorkInput.Unknown), "the board's sentence from an older firmware: no input in it");
            // not the board's sentence: nothing is read from it
            Assert.That(Work(Sentence("GNGGA,101530.40,,,,,0,00,99.99,,M,,M,,,W1")), Is.Null, "another sentence");
            Assert.That(Work(damaged), Is.Null, "a damaged sentence");
            Assert.That(Work(Sentence("PANDA,,,,,,0,W1")), Is.Null, "too short to be the board's");
        });

        // with a position the fix carries the input, and nothing is said beside it
        Assert.That(ImplementGpsSentence.TryParse(
            Sentence("PANDA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,1234,-25,3,0,W1"),
            out var fix, out var beside), Is.True);
        Assert.That(beside, Is.Null);
        Assert.That(fix.WorkInput, Is.EqualTo(ImplementWorkInput.Closed));
    }

    [Test]
    public void A_position_that_does_not_read_is_refused_and_nothing_is_taken_from_it()
    {
        // a right checksum on a latitude that is not a number (an O for a 0): a fault, not a receiver with no sky
        Assert.Multiple(() =>
        {
            foreach (var body in new[]
            {
                "PANDA,101530.40,39O7.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,1234,-25,3,0,W1",
                "PAOGI,101530.40,3907.2345678,N,abc,W,4,30,0.5,85.1,0.8,3.9,271.35,-1.72,0.4,0,W1",
                // half a position: a receiver with no sky leaves both empty, so one with no other is a fault too
                "PANDA,101530.40,3907.2345678,N,,W,1,5,,,,,65535,0,0,0,W1",
                "PAOGI,101530.40,,N,00851.6789012,W,0,0,,,,,,,,0,W0",
            })
            {
                Assert.That(ImplementGpsSentence.TryParse(Sentence(body), out var f, out var work, out int time), Is.False, body);
                Assert.That(f, Is.EqualTo(default(ImplementGpsFix)), body);
                Assert.That(work, Is.Null, "its WORK input is not taken: " + body);
                Assert.That(time, Is.EqualTo(-1), body);
            }
        });
    }

    [Test]
    public void The_receivers_time_is_given_with_a_position_and_without_one()
    {
        const int at = 10 * 360000 + 15 * 6000 + 3040;   // 10:15:30.40
        Assert.Multiple(() =>
        {
            Assert.That(ImplementGpsSentence.TryParse(Sentence("PAOGI,101530.40,,N,,W,0,0,,,,,,,,0,W1"), out _, out var w, out int t), Is.False);
            Assert.That(w, Is.EqualTo(ImplementWorkInput.Closed));
            Assert.That(t, Is.EqualTo(at), "a receiver with time and no position yet");

            Assert.That(ImplementGpsSentence.TryParse(Sentence("PANDA,,,,,,0,00,99.99,,,,65535,0,0,0,W0"), out _, out w, out t), Is.False);
            Assert.That(w, Is.EqualTo(ImplementWorkInput.Open));
            Assert.That(t, Is.EqualTo(-1), "no sky since it started: no time either");

            Assert.That(ImplementGpsSentence.TryParse(
                Sentence("PANDA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,1234,-25,3,0,W1"),
                out var fix, out _, out t), Is.True);
            Assert.That(t, Is.EqualTo(at).And.EqualTo(fix.TimeCentiseconds), "a fix's own");

            Assert.That(ImplementGpsSentence.TryParse(Sentence("GNGGA,101530.40,,,,,0,00,99.99,,M,,M,,"), out _, out _, out t), Is.False);
            Assert.That(t, Is.EqualTo(-1), "not the board's sentence");
        });
    }

    [Test]
    public void Anything_else_is_refused()
    {
        var good = Sentence("PANDA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,1.2,4.321,1234,-25,3,0");
        var badSum = (byte[])good.Clone();
        badSum[10] ^= 1;
        Assert.Multiple(() =>
        {
            Assert.That(ImplementGpsSentence.TryParse(badSum, out _), Is.False, "a damaged sentence");
            Assert.That(ImplementGpsSentence.TryParse(Sentence("GNGGA,101530.40,3907.2345678,N,00851.6789012,W,4,22,0.7,85.123,M,50,M,1.2,0"), out _), Is.False, "another sentence");
            Assert.That(ImplementGpsSentence.TryParse(Sentence("PANDA,101530.40,,N,,W,0,0,,,,,65535,0,0,0"), out _), Is.False, "no position");
            Assert.That(ImplementGpsSentence.TryParse(new byte[] { 0x80, 0x81, 0x7F, 0xC8, 3, 56, 0, 0, 0x47 }, out _), Is.False, "a PGN");
            Assert.That(ImplementGpsSentence.TryParse(ReadOnlySpan<byte>.Empty, out _), Is.False, "nothing");
        });
    }

    // The tractor heading north, its pin at the origin; the model's drill straight behind it.
    private static ImplementGpsPose Solve(double antennaE, double antennaN, double roll = double.NaN, double antennaRight = 0,
        double receiverHeading = double.NaN) =>
        ImplementGpsGeometry.Solve(antennaE, antennaN, roll, receiverHeading, 0, 0, BehindPin, Height, antennaRight,
            0, -BehindPin, 0)!.Value;

    [Test]
    public void Straight_behind_the_pin_the_real_drill_is_the_models()
    {
        var p = Solve(0, -Rail);
        Assert.Multiple(() =>
        {
            Assert.That(p.AcrossM, Is.EqualTo(0).Within(1e-9));
            Assert.That(p.AlongM, Is.EqualTo(0).Within(1e-9));
            Assert.That(p.HeadingDiffDeg, Is.EqualTo(0).Within(1e-9));
            Assert.That(p.WorkN, Is.EqualTo(-BehindPin).Within(1e-9));
        });
    }

    [Test]
    public void A_drill_slid_downhill_is_across_by_its_share_of_the_slide()
    {
        // the rail 0.30 m right of the tractor's line: the drill turned about the pin, its discs 2.55 / 3.3 of that across
        double angle = Math.Asin(0.30 / Rail);
        var p = Solve(0.30, -Rail * Math.Cos(angle));
        Assert.Multiple(() =>
        {
            Assert.That(p.AcrossM, Is.EqualTo(BehindPin * Math.Sin(angle)).Within(1e-6));
            Assert.That(p.AcrossM, Is.EqualTo(0.232).Within(0.001));
            Assert.That(p.HeadingDiffDeg, Is.EqualTo(-angle * 180 / Math.PI).Within(1e-6), "its nose points left when its tail is right");
            Assert.That(p.AlongM, Is.GreaterThan(0).And.LessThan(0.02));
        });
    }

    [Test]
    public void The_antennas_place_on_the_rail_is_taken_out()
    {
        // a dual's first antenna 1.5 m right of the centre line, the drill straight behind
        var p = Solve(1.5, -Rail, antennaRight: 1.5);
        Assert.That(p.AcrossM, Is.EqualTo(0).Within(1e-6));
        Assert.That(p.CentreE, Is.EqualTo(0).Within(1e-6));
        // ... and the receiver's own heading agrees with the line to the pin
        var q = Solve(1.5, -Rail, antennaRight: 1.5, receiverHeading: 359.2);
        Assert.That(q.ReceiverHeadingDiffDeg, Is.EqualTo(-0.8).Within(1e-6));
    }

    [Test]
    public void A_roll_to_the_right_carries_a_high_antenna_right_and_is_taken_out()
    {
        // 5 degrees to the right at 2.2 m: the antenna 0.19 m right of the ground under it
        double lean = Math.Sin(5 * Math.PI / 180) * Height;
        var leaning = Solve(lean, -Rail, roll: 5);
        var ignored = Solve(lean, -Rail);
        Assert.Multiple(() =>
        {
            Assert.That(lean, Is.EqualTo(0.192).Within(0.001));
            Assert.That(leaning.AcrossM, Is.EqualTo(0).Within(1e-6), "with the roll");
            Assert.That(ignored.AcrossM, Is.EqualTo(0.148).Within(0.002), "without it the lean reads as a slide");
        });
    }

    [Test]
    public void It_holds_on_any_heading()
    {
        // the tractor heading 250 degrees: the same slide, turned
        double h = 250 * Math.PI / 180, slide = 0.30, angle = Math.Asin(slide / Rail);
        double fe = Math.Sin(h), fn = Math.Cos(h), re = Math.Cos(h), rn = -Math.Sin(h);
        double back = Rail * Math.Cos(angle);
        var p = ImplementGpsGeometry.Solve(-fe * back + re * slide, -fn * back + rn * slide, double.NaN, double.NaN,
            0, 0, BehindPin, Height, 0, -fe * BehindPin, -fn * BehindPin, h)!.Value;
        Assert.That(p.AcrossM, Is.EqualTo(BehindPin * Math.Sin(angle)).Within(1e-6));
        Assert.That(p.HeadingRad, Is.EqualTo(h - angle).Within(1e-9));
    }

    [Test]
    public void An_antenna_on_the_pin_gives_no_pose()
    {
        Assert.That(ImplementGpsGeometry.Solve(0.2, -0.3, double.NaN, double.NaN, 0, 0, BehindPin, Height, 0, 0, -BehindPin, 0), Is.Null);
    }

    // A tow-between tool: a cart 2.4 m from the tractor's pin to its rear hitch, the tool's discs 0.9 m behind that
    // hitch, its antenna 1.6 m behind it, 0.4 m right of the centre line and 2.0 m up.
    private const double TankToHitch = 2.4, AntennaBehindHitch = 1.6, ToolBehindHitch = 0.9, TbtHeight = 2.0, TbtRight = 0.4;

    private static (double E, double N) Dir(double deg) => (Math.Sin(deg * Math.PI / 180), Math.Cos(deg * Math.PI / 180));

    // where the antenna is for a cart at tankDeg and a tool at toolDeg, the pin at the origin, with a roll
    private static (double E, double N, double HitchE, double HitchN) TowBetweenAntenna(double tankDeg, double toolDeg, double roll)
    {
        var t = Dir(tankDeg); var d = Dir(toolDeg);
        double hE = -t.E * TankToHitch, hN = -t.N * TankToHitch;
        double cE = hE - d.E * AntennaBehindHitch, cN = hN - d.N * AntennaBehindHitch;
        double rE = d.N, rN = -d.E;   // right of the tool's heading
        double side = -Math.Sin(roll * Math.PI / 180) * TbtHeight - TbtRight;
        return (cE - rE * side, cN - rN * side, hE, hN);
    }

    private static ImplementGpsPose? SolveTbt(double antennaE, double antennaN, double roll, double modelDeg,
        double antennaBehind = AntennaBehindHitch)
    {
        // the model's tool straight behind the pin at its own heading
        var m = Dir(modelDeg);
        double modelWorkE = -m.E * (TankToHitch + ToolBehindHitch), modelWorkN = -m.N * (TankToHitch + ToolBehindHitch);
        return ImplementGpsGeometry.SolveTowBetween(antennaE, antennaN, roll, double.NaN, 0, 0, TankToHitch, antennaBehind,
            ToolBehindHitch, TbtHeight, TbtRight, modelWorkE, modelWorkN, modelDeg * Math.PI / 180);
    }

    [Test]
    public void A_tow_between_tool_is_found_from_its_antenna_the_carts_length_and_the_antennas_place()
    {
        foreach (var (tank, tool, roll) in new[] { (0.0, 0.0, 0.0), (10.0, 25.0, 3.0), (-15.0, -40.0, -4.0), (170.0, 150.0, 2.0) })
        {
            var a = TowBetweenAntenna(tank, tool, roll);
            var p = SolveTbt(a.E, a.N, roll, (tank + tool) / 2);
            Assert.That(p, Is.Not.Null);
            var q = p!.Value;
            var d = Dir(tool);
            Assert.Multiple(() =>
            {
                Assert.That(q.HitchE, Is.EqualTo(a.HitchE).Within(1e-6), $"{tank}/{tool}");
                Assert.That(q.HitchN, Is.EqualTo(a.HitchN).Within(1e-6));
                Assert.That(ImplementGpsGeometry.Wrap180(q.HeadingRad * 180 / Math.PI - tool), Is.EqualTo(0).Within(1e-6));
                Assert.That(ImplementGpsGeometry.Wrap180(q.TankHeadingRad * 180 / Math.PI - tank), Is.EqualTo(0).Within(1e-6));
                Assert.That(q.WorkE, Is.EqualTo(a.HitchE - d.E * ToolBehindHitch).Within(1e-6));
                Assert.That(q.WorkN, Is.EqualTo(a.HitchN - d.N * ToolBehindHitch).Within(1e-6));
                Assert.That(q.HeadingDiffDeg, Is.EqualTo((tool - tank) / 2).Within(1e-6));
            });
        }
    }

    [Test]
    public void A_tow_between_tool_slid_to_the_right_reads_right_of_the_model()
    {
        // the cart straight behind the tractor, the tool swung 6 degrees round its hitch: its discs 0.9 m behind it
        var a = TowBetweenAntenna(0, -6, 0);
        var q = SolveTbt(a.E, a.N, 0, 0)!.Value;
        Assert.That(q.AcrossM, Is.EqualTo(Math.Sin(6 * Math.PI / 180) * ToolBehindHitch).Within(1e-6), "the discs right of the model's");
        Assert.That(q.HitchAcrossM, Is.EqualTo(0).Within(1e-6), "the cart's hitch where the model has it");
        Assert.That(q.HitchAlongM, Is.EqualTo(ToolBehindHitch).Within(1e-6), "... the tool's length ahead of the model's discs");
    }

    [Test]
    public void Of_the_two_places_the_carts_hitch_could_be_the_one_nearer_the_models_is_taken()
    {
        // tank and tool folded the same angle either side: the mirror of the hitch about the pin-antenna line is the other
        // answer; a model near each picks it
        double tool = -Math.Asin(TankToHitch / AntennaBehindHitch * Math.Sin(20 * Math.PI / 180)) * 180 / Math.PI;
        var a = TowBetweenAntenna(20, tool, 0);
        var q = SolveTbt(a.E, a.N, 0, 15)!.Value;
        Assert.That(q.HitchE, Is.EqualTo(a.HitchE).Within(1e-6));
        Assert.That(a.HitchE, Is.LessThan(-0.5));
        var mirror = SolveTbt(a.E, a.N, 0, -15)!.Value;
        Assert.That(mirror.HitchE, Is.GreaterThan(0.5), "the model on the other side: the other answer");
    }

    [Test]
    public void A_tow_between_chain_that_does_not_reach_the_antenna_or_an_antenna_not_placed_gives_no_pose()
    {
        Assert.That(SolveTbt(0, -(TankToHitch + AntennaBehindHitch + 1.0), 0, 0), Is.Null, "a metre further than the chain reaches");
        Assert.That(SolveTbt(0, -(TankToHitch + AntennaBehindHitch + 0.3), 0, 0), Is.Not.Null, "within the slack of a tape's measure");
        Assert.That(SolveTbt(0, -4, 0, 0, antennaBehind: 0), Is.Null, "the antenna's place not set");
    }
}
