// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.State;
using AgOpenWeb.Services;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using AgOpenWeb.Services.Track;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Pins the PGN 253 -> AutoSteerService -> StateUpdated chain so the
/// wizard's physical-switch gate sees the operator console toggle the
/// moment a fresh PGN 253 arrives, not after the next GPS packet.
///
/// Pre-fix bug surfaced on bench-test of #381: <c>ProcessSteerData</c>
/// updated <c>_lastSteerData</c> and the switch mirrors but never fired
/// <c>StateUpdated</c>, so the wizard's <c>OnStateUpdated</c> handler
/// stayed asleep on switch-only changes.
/// </summary>
[TestFixture]
[NonParallelizable] // ConfigurationStore singleton.
public class AutoSteerSteerSwitchChainTests
{
    private IUdpCommunicationService _udp = null!;
    private AutoSteerService _service = null!;

    [SetUp]
    public void SetUp()
    {
        ConfigurationStore.SetInstance(new ConfigurationStore());

        _udp = Substitute.For<IUdpCommunicationService>();
        var guidance = Substitute.For<ITrackGuidanceService>();
        var gps = Substitute.For<IGpsService>();
        _service = new AutoSteerService(guidance, _udp, gps, ConfigurationStore.Instance);
        _service.Start();
    }

    [TearDown]
    public void TearDown()
    {
        _service.Stop();
    }

    /// <summary>
    /// Build a wire-valid PGN 253 packet (steer angle + switch + PWM)
    /// matching the format the simulator's VirtualSteerModule emits. We
    /// hand-construct rather than reuse a builder so the test stays
    /// self-contained and the bit layout is documented inline.
    ///
    /// Format: [0x80, 0x81, Source(0x7F), 0xFD, 8, AngleLo, AngleHi,
    ///          HeadingLo, HeadingHi, RollLo, RollHi, Switches, PWM, CRC]
    /// </summary>
    private static byte[] BuildPgn253(short angleX100, bool steerSwitch,
        bool workSwitchActive, byte pwm)
    {
        var packet = new byte[14];
        packet[0] = 0x80;
        packet[1] = 0x81;
        packet[2] = 0x7F;        // source = steer module
        packet[3] = 0xFD;        // PGN 253
        packet[4] = 8;           // payload length
        packet[5] = (byte)(angleX100 & 0xFF);
        packet[6] = (byte)((angleX100 >> 8) & 0xFF);
        packet[7] = 0; packet[8] = 0;  // deprecated heading
        packet[9] = 0; packet[10] = 0; // deprecated roll
        // Switch byte: bit 0 work (INVERTED: 0=ON), bit 1 steer, bit 2 remote.
        byte switches = 0;
        if (!workSwitchActive) switches |= 0x01;  // inverted
        if (steerSwitch) switches |= 0x02;
        packet[11] = switches;
        packet[12] = pwm;
        // CRC: sum of bytes 2 through 12.
        byte crc = 0;
        for (int i = 2; i <= 12; i++) crc += packet[i];
        packet[13] = crc;
        return packet;
    }

    private void RaiseSteerDataPgn(byte[] packet)
    {
        _udp.DataReceived += Raise.Event<EventHandler<UdpDataReceivedEventArgs>>(
            _udp,
            new UdpDataReceivedEventArgs { Data = packet, PGN = 0xFD });
    }

    [Test]
    public void Pgn253WithSteerSwitchBit_UpdatesLastSteerData()
    {
        // SteerSwitchActive on the parsed packet must flow into
        // LastSteerData so the wizard's OnStateUpdated handler — which
        // reads LastSteerData.SteerSwitchActive — can gate correctly.
        RaiseSteerDataPgn(BuildPgn253(angleX100: 1000, steerSwitch: true,
            workSwitchActive: false, pwm: 42));

        Assert.That(_service.LastSteerData.SteerSwitchActive, Is.True);
        Assert.That(_service.LastSteerData.PwmDisplay, Is.EqualTo(42));
        Assert.That(_service.LastSteerData.ActualSteerAngle, Is.EqualTo(10.0).Within(0.01));
    }

    [Test]
    public void Pgn253SwitchTransition_FiresStateUpdated()
    {
        // First packet establishes the baseline; the second flips the
        // steer switch and must drive StateUpdated so wizard gates wake
        // up without waiting for the next GPS packet.
        RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: false,
            workSwitchActive: false, pwm: 0));

        int callCount = 0;
        _service.StateUpdated += (_, _) => callCount++;

        RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: true,
            workSwitchActive: false, pwm: 0));

        Assert.That(callCount, Is.EqualTo(1),
            "StateUpdated must fire when the steer-switch bit changes");
        Assert.That(_service.LastSteerData.SteerSwitchActive, Is.True);
    }

    [Test]
    public void States_are_numbered_in_the_order_they_are_made()
    {
        // Fork (Sourcery on fork #674): the states come from the GPS thread and the PGN 253 receive threads, so a
        // subscriber that keeps the last one tells a state handed over late by its number
        var numbers = new List<long>();
        _service.StateUpdated += (_, s) => numbers.Add(s.Number);

        RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: false, workSwitchActive: false, pwm: 0));
        RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: true, workSwitchActive: false, pwm: 0));
        RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: false, workSwitchActive: false, pwm: 0));

        Assert.That(numbers, Has.Count.GreaterThanOrEqualTo(2));
        Assert.That(numbers, Is.Ordered.Ascending.And.Unique);
        Assert.That(numbers[0], Is.GreaterThan(0));
    }

    [Test]
    public void A_state_numbered_on_a_receive_thread_reads_the_state_before_the_gps_thread_numbers_its_next()
    {
        // Fork (Sourcery's eighteenth review of fork #674): the GPS thread and a PGN 253 receive thread make states at
        // once. The receive thread is held just after its state has its number; meanwhile the GPS thread publishes two
        // fixes. Numbered apart from reading the state, the receive thread's state then read the second fix's place under
        // a lower number than the GPS thread's state of the first: a subscriber that keeps the highest number kept the
        // older place. Numbered and read in one step, the GPS thread's states wait for it.
        var states = new System.Collections.Concurrent.ConcurrentQueue<VehicleStateSnapshot>();
        RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: false, workSwitchActive: false, pwm: 0));
        _service.ProcessSimulatedPosition(0, 0, 0, 0, 1, 4, 12, 0.9, 0, northing: 0, measuredBy: true);
        _service.StateUpdated += (_, s) => states.Enqueue(s);

        using var receiveNumbered = new System.Threading.ManualResetEventSlim(false);
        using var gpsAtGate = new System.Threading.ManualResetEventSlim(false);
        using var twoFixesDone = new System.Threading.ManualResetEventSlim(false);
        int receiveThread = 0;
        bool gpsHeld = false;

        var gps = new System.Threading.Thread(() =>
        {
            receiveNumbered.Wait(5000);
            _service.ProcessSimulatedPosition(0, 0, 0, 0, 1, 4, 12, 0.9, 0, northing: 1, measuredBy: true);
            _service.ProcessSimulatedPosition(0, 0, 0, 0, 1, 4, 12, 0.9, 0, northing: 2, measuredBy: true);
            twoFixesDone.Set();
        });
        var receive = new System.Threading.Thread(() =>
        {
            System.Threading.Volatile.Write(ref receiveThread, Environment.CurrentManagedThreadId);
            RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: true, workSwitchActive: false, pwm: 0));   // a switch changed
        });
        // the GPS thread says when it comes to make its first state, so a GPS thread that was not run yet is never
        // taken for one that waits (Sourcery's twentieth review)
        _service.SnapshotWanted = () =>
        {
            if (Environment.CurrentManagedThreadId == gps.ManagedThreadId) gpsAtGate.Set();
        };
        _service.SnapshotNumbered = () =>
        {
            if (Environment.CurrentManagedThreadId != System.Threading.Volatile.Read(ref receiveThread)) return;
            receiveNumbered.Set();
            // once it has come to its state, the GPS thread either publishes both fixes (nothing holds it back) or is
            // blocked waiting for this one; looked at until one of the two is seen, 5 s at most
            bool atGate = gpsAtGate.Wait(5000);
            long until = Environment.TickCount64 + 5000;
            while (atGate && !twoFixesDone.IsSet && Environment.TickCount64 < until
                   && (gps.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
                System.Threading.Thread.Sleep(1);
            gpsHeld = atGate && !twoFixesDone.IsSet
                && (gps.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;
        };

        gps.Start();
        receive.Start();
        Assert.That(receive.Join(10000) && gps.Join(10000), Is.True);
        _service.SnapshotNumbered = null;
        _service.SnapshotWanted = null;

        var byNumber = new List<VehicleStateSnapshot>(states);
        byNumber.Sort((a, b) => a.Number.CompareTo(b.Number));
        Assert.Multiple(() =>
        {
            Assert.That(byNumber, Has.Count.EqualTo(3), "the receive thread's state and the two fixes'");
            Assert.That(gpsHeld, Is.True, "the GPS thread came to its state and waited for the one being numbered");
            for (int i = 1; i < byNumber.Count; i++)
                Assert.That(byNumber[i].Northing, Is.GreaterThanOrEqualTo(byNumber[i - 1].Northing),
                    $"state {byNumber[i].Number} read an older place than state {byNumber[i - 1].Number}");
            Assert.That(_service.LatestSnapshot!.Value.Northing, Is.EqualTo(2), "the latest is the last fix's");
        });
    }

    [Test]
    public void Pgn253SteadyState_DoesNotSpamStateUpdated()
    {
        // The PGN 253 stream runs at 10 Hz; if every packet fired
        // StateUpdated, UI subscribers would re-render constantly even
        // when nothing useful changed. Guard against future regression
        // where someone moves the NotifyStateUpdated call out of the
        // 'switchChanged' branch.
        RaiseSteerDataPgn(BuildPgn253(0, steerSwitch: true,
            workSwitchActive: false, pwm: 0));

        int callCount = 0;
        _service.StateUpdated += (_, _) => callCount++;

        // Three identical packets — only the angle is changing, switches
        // and remote stay the same.
        RaiseSteerDataPgn(BuildPgn253(100, steerSwitch: true,
            workSwitchActive: false, pwm: 50));
        RaiseSteerDataPgn(BuildPgn253(200, steerSwitch: true,
            workSwitchActive: false, pwm: 60));
        RaiseSteerDataPgn(BuildPgn253(300, steerSwitch: true,
            workSwitchActive: false, pwm: 70));

        Assert.That(callCount, Is.EqualTo(0),
            "Angle/PWM-only updates must not fire StateUpdated " +
            "(GPS-receive path handles per-cycle notifications)");
    }

    [Test]
    public void A_pgn253_handed_over_after_a_later_one_is_not_kept_as_the_last()
    {
        // Each socket has a receive loop of its own, so a PGN 253 can be handed over after one that came off
        // another socket later. Kept, the older reading replaced the newer one and was given the later time, and
        // the steer wizard's left / right check counted it as fresh (Sourcery on fork #652).
        long earlier = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency; // 1 s ago
        long later = earlier + System.Diagnostics.Stopwatch.Frequency / 20; // 50 ms after it
        Receive(BuildPgn253(500, steerSwitch: true, workSwitchActive: false, pwm: 80), later);
        var (keptData, keptAt, keptTicks) = _service.LastSteerReading;

        Receive(BuildPgn253(100, steerSwitch: true, workSwitchActive: false, pwm: 40), earlier);

        var (data, at, ticks) = _service.LastSteerReading;
        Assert.Multiple(() =>
        {
            Assert.That(data.PwmDisplay, Is.EqualTo(80), "the one that came last is kept");
            Assert.That(data.ActualSteerAngle, Is.EqualTo(5.0).Within(0.01));
            Assert.That(at, Is.EqualTo(keptAt), "with its own time");
            Assert.That((keptTicks, ticks), Is.EqualTo((later, later)), "and the stamp it came off its socket with");
            Assert.That(keptData.PwmDisplay, Is.EqualTo(80));
        });

        // One that came after it is kept, with the time it came off its socket, not the time it was handled.
        // Handled 200 ms after it came: by the time it was handled, its time would be 200 ms later than that.
        long cameAt = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency / 5;
        Receive(BuildPgn253(700, steerSwitch: true, workSwitchActive: false, pwm: 90), cameAt);
        DateTime handled = DateTime.UtcNow;
        (data, at, ticks) = _service.LastSteerReading;
        Assert.Multiple(() =>
        {
            Assert.That(data.PwmDisplay, Is.EqualTo(90));
            Assert.That(ticks, Is.EqualTo(cameAt), "its stamp is the one it came off its socket with");
            Assert.That(at, Is.EqualTo(handled.AddMilliseconds(-200)).Within(TimeSpan.FromMilliseconds(50)),
                "its time is when it came off its socket");
        });
    }

    [Test]
    public void A_pgn253_that_came_before_the_one_kept_changes_nothing()
    {
        // Dropped as the last reading but still written into the vehicle state, told to the screens and
        // judged by the runaway detector, an older reading's switches and wheel angle went over the newer
        // one's (Sourcery on fork #652). It is dropped whole: here its steer switch differs from the one kept,
        // which was told to the screens at once.
        long earlier = System.Diagnostics.Stopwatch.GetTimestamp();
        long later = earlier + System.Diagnostics.Stopwatch.Frequency / 20; // 50 ms after it
        Receive(BuildPgn253(500, steerSwitch: true, workSwitchActive: false, pwm: 80), later);
        int told = 0;
        _service.StateUpdated += (_, _) => told++;

        Receive(BuildPgn253(100, steerSwitch: false, workSwitchActive: true, pwm: 40), earlier);

        Assert.Multiple(() =>
        {
            Assert.That(told, Is.EqualTo(0), "the older reading's switches are not told");
            Assert.That(_service.LastSteerData.SteerSwitchActive, Is.True);
            Assert.That(_service.LastSteerData.ActualSteerAngle, Is.EqualTo(5.0).Within(0.01));
            // Nor written into the vehicle state: its wheel angle and switches are the later one's.
            var (angle, steerSwitch, workSwitch) = _service.StateFromModule;
            Assert.That(angle, Is.EqualTo(5.0).Within(0.01), "the vehicle state's wheel angle is the later one's");
            Assert.That((steerSwitch, workSwitch), Is.EqualTo((true, false)), "and its switches");
        });

        // A later one with the switch off is a change from the one kept, and is told.
        Receive(BuildPgn253(100, steerSwitch: false, workSwitchActive: false, pwm: 40), later + 1);
        Assert.That(told, Is.EqualTo(1));
    }

    private void Receive(byte[] packet, long receivedTicks) =>
        _udp.DataReceived += Raise.Event<EventHandler<UdpDataReceivedEventArgs>>(
            _udp, new UdpDataReceivedEventArgs { Data = packet, PGN = 0xFD, ReceivedTicks = receivedTicks });
}
