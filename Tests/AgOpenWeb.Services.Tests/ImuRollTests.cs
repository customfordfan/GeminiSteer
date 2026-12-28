// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using AgOpenWeb.Models;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Services.AutoSteer;
using AgOpenWeb.Services.Interfaces;
using NSubstitute;

namespace AgOpenWeb.Services.Tests;

/// <summary>
/// Roll from the steer module's IMU (PGN 253) or an external IMU (PGN 211) when the GPS
/// sentence carries none, as AgOpenGPS does (#353): 8888 = no IMU, roll invert and roll
/// zero applied, PGN 212 drops it, and a fix with its own roll keeps it.
/// </summary>
[TestFixture]
public class ImuRollTests
{
    private IUdpCommunicationService _udp = null!;
    private ConfigurationStore _config = null!;
    private AutoSteerService _steer = null!;
    private List<double> _rolls = null!;
    private List<bool> _read = null!;
    private List<double> _sent = null!;
    private List<long> _sentAge = null!;

    [SetUp]
    public void SetUp()
    {
        _udp = Substitute.For<IUdpCommunicationService>();
        var gps = Substitute.For<IGpsService>();
        _rolls = new List<double>();
        _read = new List<bool>();
        _sent = new List<double>();
        _sentAge = new List<long>();
        gps.When(g => g.UpdateGpsData(Arg.Any<GpsData>())).Do(ci =>
        {
            _rolls.Add(ci.Arg<GpsData>().ImuRoll);
            _read.Add(ci.Arg<GpsData>().RollRead);
            _sent.Add(ci.Arg<GpsData>().RollSent);
            _sentAge.Add(ci.Arg<GpsData>().RollSentAgeMs);
        });
        _config = new ConfigurationStore();
        _steer = new AutoSteerService(Substitute.For<ITrackGuidanceService>(), _udp, gps, _config);
        _steer.Start();
    }

    [TearDown]
    public void TearDown() => _steer.Stop();

    // $PANDA with IMU heading 65535 (no IMU on the GPS side, so no roll), or with roll ×10.
    private void FeedPanda(int? rollX10 = null)
    {
        string imu = rollX10 is int r ? "900," + r.ToString(CultureInfo.InvariantCulture) : "65535,0";
        string body = "PANDA,123456.00,4806.0000,N,01131.0000,E,4,12,0.9,100.0,0.0,5.5," + imu + ",0,0.00";
        byte checksum = 0;
        foreach (char c in body) checksum ^= (byte)c;
        _steer.ProcessGpsDatagram(Encoding.ASCII.GetBytes($"${body}*{checksum:X2}"), GpsSource.ModulePort);
    }

    // $PAOGI (a dual receiver's heading and roll, decimal degrees) with the roll field as given.
    private static byte[] Paogi(string rollField)
    {
        string body = "PAOGI,123456.00,4806.0000,N,01131.0000,E,4,12,0.9,100.0,0.0,5.5,95.0," + rollField + ",0,0.00";
        byte checksum = 0;
        foreach (char c in body) checksum ^= (byte)c;
        return Encoding.ASCII.GetBytes($"${body}*{checksum:X2}");
    }

    // Any NMEA sentence with its checksum.
    private static byte[] Nmea(string body)
    {
        byte checksum = 0;
        foreach (char c in body) checksum ^= (byte)c;
        return Encoding.ASCII.GetBytes($"${body}*{checksum:X2}");
    }

    private static byte[] Packet(byte pgn, short a, short b)
    {
        var p = new byte[14];
        p[0] = 0x80; p[1] = 0x81; p[2] = 0x7F; p[3] = pgn; p[4] = 8;
        if (pgn == PgnNumbers.IMU_DATA) { p[5] = (byte)a; p[6] = (byte)(a >> 8); p[7] = (byte)b; p[8] = (byte)(b >> 8); }
        else { p[9] = (byte)b; p[10] = (byte)(b >> 8); p[11] = 0x01; } // PGN 253: roll at 9-10, work switch off
        for (int i = 2; i <= 12; i++) p[13] += p[i];
        return p;
    }

    private void Raise(byte[] packet) =>
        _udp.DataReceived += NSubstitute.Raise.Event<EventHandler<UdpDataReceivedEventArgs>>(
            _udp, new UdpDataReceivedEventArgs { Data = packet, PGN = packet[3] });

    private void SteerModuleRoll(short rollX10) => Raise(Packet(PgnNumbers.AUTOSTEER_DATA, 0, rollX10));

    [Test]
    public void Steer_module_roll_is_used_when_the_sentence_has_none()
    {
        FeedPanda();
        SteerModuleRoll(25);
        FeedPanda();
        Assert.That(_rolls, Is.EqualTo(new[] { 0.0, 2.5 }).Within(1e-9));
    }

    [Test]
    public void Steer_module_roll_gets_roll_invert_and_roll_zero()
    {
        _config.Ahrs.IsRollInvert = true;
        _config.Ahrs.RollZero = 0.5;
        SteerModuleRoll(25);
        FeedPanda();
        Assert.That(_rolls[^1], Is.EqualTo(-3.0).Within(1e-9));
    }

    [Test]
    public void Roll_8888_means_no_imu()
    {
        SteerModuleRoll(8888);
        FeedPanda();
        Assert.That(_rolls[^1], Is.Zero);
    }

    [Test]
    public void Sentence_roll_wins_over_the_steer_module()
    {
        SteerModuleRoll(25);
        FeedPanda(rollX10: 12);
        Assert.That(_rolls[^1], Is.EqualTo(1.2).Within(1e-9));
    }

    [Test]
    public void External_imu_roll_is_used_until_it_disconnects()
    {
        Raise(Packet(PgnNumbers.IMU_DATA, 900, -31));
        FeedPanda();
        Raise(new byte[] { 0x80, 0x81, 0x7F, PgnNumbers.IMU_DISCONNECT, 1, 1, 0 });
        FeedPanda();
        Assert.That(_rolls, Is.EqualTo(new[] { -3.1, 0.0 }).Within(1e-9));
    }

    [Test]
    public void Imu_roll_goes_stale_when_the_module_stops_sending_it()
    {
        SteerModuleRoll(25);
        Thread.Sleep((int)AutoSteerService.ImuRollStaleMs + 100);
        FeedPanda();
        Assert.That(_rolls[^1], Is.Zero);
    }

    // Fork, after Sourcery's review of fork #656: the roll zero by turning round takes only a fix whose roll was read
    // (GpsData.RollRead), and takes it back to the roll as sent with the settings in use.

    [Test]
    public void A_fix_with_no_roll_and_no_imu_ever_heard_carries_no_roll_read()
    {
        FeedPanda();
        Assert.Multiple(() =>
        {
            Assert.That(_rolls[^1], Is.Zero);
            Assert.That(_read[^1], Is.False, "no IMU heard since the start is no roll, not a roll of 0");
        });
        SteerModuleRoll(25);
        FeedPanda();
        Assert.That(_read[^1], Is.True);
    }

    [Test]
    public void The_imu_roll_is_calibrated_with_the_settings_in_use_when_the_fix_is_published()
    {
        SteerModuleRoll(25);
        _config.Ahrs.IsRollInvert = true;   // changed after the IMU's roll came, before the fix
        _config.Ahrs.RollZero = 0.5;
        FeedPanda();
        Assert.That(_rolls[^1], Is.EqualTo(-3.0).Within(1e-9), "-(2.5) - 0.5, not the 2.5 of the settings before");
    }

    [Test]
    public void A_paogi_roll_field_that_does_not_read_is_no_roll()
    {
        _config.Ahrs.RollZero = 0.5;
        _steer.ProcessGpsDatagram(Paogi("1.25"), GpsSource.ModulePort);
        _steer.ProcessGpsDatagram(Paogi("abc"), GpsSource.ModulePort);
        Assert.Multiple(() =>
        {
            Assert.That(_rolls, Is.EqualTo(new[] { 0.75, 0.0 }).Within(1e-9));
            Assert.That(_read, Is.EqualTo(new[] { true, false }), "it was taken as a roll of 0 less the zero");
        });
    }

    [Test]
    public void The_tools_parser_gives_the_sentence_s_roll_as_the_pipeline_does()
    {
        var gps = Substitute.For<IGpsService>();
        GpsData? fix = null;
        gps.When(g => g.UpdateGpsData(Arg.Any<GpsData>())).Do(ci => fix = ci.Arg<GpsData>());
        _config.Ahrs.RollZero = 0.5;
        var parser = new NmeaParserServiceFast(gps, _config);
        Assert.That(parser.ParseSpan(Paogi("1.25")), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(fix!.ImuRoll, Is.EqualTo(0.75).Within(1e-9));
            Assert.That(fix.RollRead, Is.True);
        });
        Assert.That(parser.ParseSpan(Paogi("")), Is.True);
        Assert.That(fix!.RollRead, Is.False);
    }

    // Fork, after Sourcery's twelfth review of fork #674: Zero Now takes the level from the roll as sent, so every fix
    // carries it beside the roll calibrated with the settings in use (GpsData.RollSent), NaN with no roll read.

    [Test]
    public void A_fix_carries_the_roll_as_sent_before_invert_and_zero_whatever_gave_it()
    {
        _config.Ahrs.IsRollInvert = true;
        _config.Ahrs.RollZero = 0.5;
        FeedPanda();                                                   // no roll at all
        _steer.ProcessGpsDatagram(Paogi("1.25"), GpsSource.ModulePort);  // the sentence's roll
        _steer.ProcessGpsDatagram(Paogi("abc"), GpsSource.ModulePort);   // a roll field that does not read
        SteerModuleRoll(25);
        FeedPanda();                                                   // the steer module's IMU
        Assert.Multiple(() =>
        {
            Assert.That(_sent[0], Is.NaN, "no roll read");
            Assert.That(_sent[1], Is.EqualTo(1.25).Within(1e-9));
            Assert.That(_rolls[1], Is.EqualTo(-1.75).Within(1e-9), "calibrated: -(1.25) - 0.5");
            Assert.That(_sent[2], Is.NaN);
            Assert.That(_sent[3], Is.EqualTo(2.5).Within(1e-9));
            Assert.That(_rolls[3], Is.EqualTo(-3.0).Within(1e-9));
        });
    }

    // Fork, after Sourcery's sixteenth review of fork #674: a module's roll is carried by every fix until it is a second
    // old, and Zero Now's last second goes by when it was measured, so each fix says how old its roll is.

    [Test]
    public void A_fix_says_how_old_its_roll_is()
    {
        long now = 1_000_000;   // a clock the test moves on (Sourcery's eighteenth review: a sleep could pass the second)
        _steer.RollClock = () => now;
        _steer.ProcessGpsDatagram(Paogi("1.25"), GpsSource.ModulePort);   // the sentence's own roll
        SteerModuleRoll(25);
        now += 300;
        FeedPanda();                                                     // the module's, carried 0.3 s on
        now += AutoSteerService.ImuRollStaleMs - 300;
        FeedPanda();                                                     // a second old: still carried
        now += 1;
        FeedPanda();                                                     // older: none
        Assert.Multiple(() =>
        {
            Assert.That(_sentAge[0], Is.Zero, "the sentence's own");
            Assert.That(_sent[1], Is.EqualTo(2.5).Within(1e-9));
            Assert.That(_sentAge[1], Is.EqualTo(300L), "the module's, as old as it is");
            Assert.That(_sentAge[2], Is.EqualTo(AutoSteerService.ImuRollStaleMs));
            Assert.That(_read[3], Is.False);
            Assert.That(_sent[3], Is.NaN);
        });
    }

    // Fork, after Sourcery's seventeenth review of fork #674: the state keeps the last fix's sentence roll until the next
    // fix, so a snapshot made with the GPS silent (a PGN 253 switch change) read it as the tractor's roll now.

    // A PGN 253 with no IMU roll (8888) and the switches' byte as given, so a change of it makes a snapshot.
    private void SteerSwitches(byte switches)
    {
        var p = Packet(PgnNumbers.AUTOSTEER_DATA, 0, 8888);
        p[11] = switches;
        p[13] = 0;
        for (int i = 2; i <= 12; i++) p[13] += p[i];
        Raise(p);
    }

    [Test]
    public void A_snapshot_made_with_the_gps_silent_a_second_carries_no_roll_read()
    {
        long now = 1_000_000;
        _steer.RollClock = () => now;
        _steer.ProcessGpsDatagram(Paogi("1.25"), GpsSource.ModulePort);
        SteerSwitches(0x01);
        SteerSwitches(0x03);   // a switch changed: a snapshot, the fix just heard
        var fresh = _steer.LatestSnapshot!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(fresh.RollRead, Is.True);
            Assert.That(fresh.RollSent, Is.EqualTo(1.25).Within(1e-9));
            Assert.That(fresh.RollAgeMs, Is.Zero, "the fix just heard");
        });

        now += AutoSteerService.ImuRollStaleMs;
        SteerSwitches(0x01);   // a second on: still the fix's roll, and how old it is (Sourcery's twenty-first review)
        Assert.Multiple(() =>
        {
            Assert.That(_steer.LatestSnapshot!.Value.RollSent, Is.EqualTo(1.25).Within(1e-9));
            Assert.That(_steer.LatestSnapshot!.Value.RollAgeMs, Is.EqualTo(AutoSteerService.ImuRollStaleMs));
        });

        now += 100;
        SteerSwitches(0x03);   // the GPS silent since
        var silent = _steer.LatestSnapshot!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(silent.Number, Is.GreaterThan(fresh.Number));
            Assert.That(silent.RollRead, Is.False, "the last fix's roll, 1.1 s old, is not the tractor's now");
            Assert.That(silent.RollSent, Is.NaN);
            Assert.That(silent.Roll, Is.Zero);
            Assert.That(silent.RollAgeMs, Is.Zero, "no roll, no age");
        });
    }

    [Test]
    public void A_sentence_that_gives_no_fix_publishes_nothing_and_leaves_the_rolls_time_as_it_was()
    {
        // Sourcery's twenty-second review on fork #674 took every sentence parsed to be published, so the sentences a
        // receiver sends after its last fix with a roll would keep that roll fresh. Only a fix is published (the parser
        // takes a sentence that gives none for no fix: ProcessGpsDatagram goes on to the next), and every fix sets or
        // clears its own roll (NmeaParserServiceFastTests.ParseIntoState_EverySentenceThatGivesAFixSetsOrClearsItsOwnRoll).
        long now = 1_000_000;
        _steer.RollClock = () => now;
        _steer.ProcessGpsDatagram(Paogi("1.25"), GpsSource.ModulePort);
        Assert.That(_rolls, Has.Count.EqualTo(1));

        now += 800;
        _steer.ProcessGpsDatagram(Nmea("GPGSA,A,3,04,05,09,12,,,,,,,,,2.5,1.3,2.1"), GpsSource.ModulePort);   // no fix sentence
        _steer.ProcessGpsDatagram(Nmea("GNVTG,95.0,T,,M,0.0,N,0.0,K,D"), GpsSource.ModulePort);    // an epoch's member, no position
        _steer.ProcessGpsDatagram(Nmea("GPZDA,123457.00,13,12,2026,00,00"), GpsSource.ModulePort);
        Assert.That(_rolls, Has.Count.EqualTo(1), "nothing published for them");

        now += 300;
        SteerSwitches(0x01);
        SteerSwitches(0x03);
        var snapshot = _steer.LatestSnapshot!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.RollRead, Is.False, "the fix's roll, 1.1 s old: the sentences after it did not make it fresh");
            Assert.That(snapshot.RollSent, Is.NaN);
        });
    }

    [Test]
    public void A_snapshot_carries_the_roll_of_the_last_fix_published_never_one_the_parser_is_writing()
    {
        // Sourcery's nineteenth review on fork #674: a snapshot read the roll from the state the receive thread was parsing
        // into, so one made on a PGN 253 thread could take a sentence's roll half written, or with the last fix's time
        _steer.ProcessGpsDatagram(Paogi("1.25"), GpsSource.ModulePort);
        SteerSwitches(0x01);
        VehicleStateSnapshot? between = null;
        _steer.FixParsed = () =>
        {
            SteerSwitches(0x03);   // a switch changed with the next sentence parsed into the state, its fix not published
            between = _steer.LatestSnapshot;
        };
        _steer.ProcessGpsDatagram(Paogi("2.5"), GpsSource.ModulePort);
        _steer.FixParsed = null;
        SteerSwitches(0x01);
        var after = _steer.LatestSnapshot!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(between!.Value.RollRead, Is.True);
            Assert.That(between.Value.RollSent, Is.EqualTo(1.25).Within(1e-9), "the fix published, not the one parsed");
            Assert.That(between.Value.Roll, Is.EqualTo(1.25).Within(1e-9));
            Assert.That(after.RollSent, Is.EqualTo(2.5).Within(1e-9), "once published, the new one");
            Assert.That(after.Roll, Is.EqualTo(2.5).Within(1e-9));
        });
    }

    [Test]
    public void The_tools_parser_gives_the_roll_as_sent_too()
    {
        var gps = Substitute.For<IGpsService>();
        GpsData? fix = null;
        gps.When(g => g.UpdateGpsData(Arg.Any<GpsData>())).Do(ci => fix = ci.Arg<GpsData>());
        _config.Ahrs.IsRollInvert = true;
        _config.Ahrs.RollZero = 0.5;
        var parser = new NmeaParserServiceFast(gps, _config);
        Assert.That(parser.ParseSpan(Paogi("1.25")), Is.True);
        Assert.That(fix!.RollSent, Is.EqualTo(1.25).Within(1e-9));
        Assert.That(parser.ParseSpan(Paogi("")), Is.True);
        Assert.That(fix!.RollSent, Is.NaN);
    }
}
