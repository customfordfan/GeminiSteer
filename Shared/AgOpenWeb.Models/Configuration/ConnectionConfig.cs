// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using CommunityToolkit.Mvvm.ComponentModel;

namespace AgOpenWeb.Models.Configuration;

/// <summary>
/// Network and communication configuration.
/// Replaces: NTRIP and AgShare parts of AppSettings
/// </summary>
public class ConnectionConfig : SettingsObject
{
    // NTRIP
    private string _ntripCasterHost = string.Empty;
    public string NtripCasterHost
    {
        get => _ntripCasterHost;
        set => SetProperty(ref _ntripCasterHost, value);
    }

    private int _ntripCasterPort = 2101;
    public int NtripCasterPort
    {
        get => _ntripCasterPort;
        set => Set(ref _ntripCasterPort, value);
    }

    private string _ntripMountPoint = string.Empty;
    public string NtripMountPoint
    {
        get => _ntripMountPoint;
        set => SetProperty(ref _ntripMountPoint, value);
    }

    private string _ntripUsername = string.Empty;
    public string NtripUsername
    {
        get => _ntripUsername;
        set => SetProperty(ref _ntripUsername, value);
    }

    private string _ntripPassword = string.Empty;
    public string NtripPassword
    {
        get => _ntripPassword;
        set => SetProperty(ref _ntripPassword, value);
    }

    private bool _ntripAutoConnect;
    public bool NtripAutoConnect
    {
        get => _ntripAutoConnect;
        set => SetProperty(ref _ntripAutoConnect, value);
    }

    // AgShare
    private string _agShareServer = "https://agshare.agopengps.com";
    public string AgShareServer
    {
        get => _agShareServer;
        set => SetProperty(ref _agShareServer, value);
    }

    private string _agShareApiKey = string.Empty;
    public string AgShareApiKey
    {
        get => _agShareApiKey;
        set => SetProperty(ref _agShareApiKey, value);
    }

    private bool _agShareEnabled;
    public bool AgShareEnabled
    {
        get => _agShareEnabled;
        set => SetProperty(ref _agShareEnabled, value);
    }

    // RTCM corrections go to the GPS module's own address when it is known. On: always
    // broadcast them to the modules' subnet, as AgIO does, for a setup where something
    // other than the module sending positions needs them too.
    private bool _rtcmBroadcast;
    public bool RtcmBroadcast
    {
        get => _rtcmBroadcast;
        set => SetProperty(ref _rtcmBroadcast, value);
    }

    // A GPS on a trailed implement (Network IO, fork only; Models/GPS/ImplementGps.cs): listen on UDP 9990 for an AiO
    // board in its "Implement" role, draw where the implement really is and write it to a file. Off by default.
    private bool _implementGpsEnabled;
    public bool ImplementGpsEnabled
    {
        get => _implementGpsEnabled;
        set => SetProperty(ref _implementGpsEnabled, value);
    }

    // ... its position antenna's height over the ground (m), for the roll
    private double _implementGpsAntennaHeight = 2.0;
    public double ImplementGpsAntennaHeight
    {
        get => _implementGpsAntennaHeight;
        set => Set(ref _implementGpsAntennaHeight, value);
    }

    // ... how far right of the implement's centre line that antenna is (m, - = left): a dual's first antenna is on the right
    private double _implementGpsAntennaRight;
    public double ImplementGpsAntennaRight
    {
        get => _implementGpsAntennaRight;
        set => Set(ref _implementGpsAntennaRight, value);
    }

    // ... a tow-between tool only: how far behind the tool's hitch on the cart that antenna is, along the tool's centre
    // line (m); 0 = not measured, no pose
    private double _implementGpsAntennaBehindHitch;
    public double ImplementGpsAntennaBehindHitch
    {
        get => _implementGpsAntennaBehindHitch;
        set => Set(ref _implementGpsAntennaBehindHitch, value);
    }

    // ... its roll the other way round (the board turned in its box), and the roll it reads on level ground (degrees)
    private bool _implementGpsRollInvert;
    public bool ImplementGpsRollInvert
    {
        get => _implementGpsRollInvert;
        set => SetProperty(ref _implementGpsRollInvert, value);
    }

    private double _implementGpsRollZero;
    public double ImplementGpsRollZero
    {
        get => _implementGpsRollZero;
        set => Set(ref _implementGpsRollZero, value);
    }

    // ... its board's WORK input (a sensor: the implement in work or lifted) takes the place of the tractor module's work
    // switch for Tool > Switches > Work switch, so the sections go on and off with it. Off by default.
    private bool _implementGpsWorkSwitch;
    public bool ImplementGpsWorkSwitch
    {
        get => _implementGpsWorkSwitch;
        set => SetProperty(ref _implementGpsWorkSwitch, value);
    }

    // ... steer the tractor so the implement stays on the line (passive implement steering, phase 8; fork only): the
    // implement's measured place drives the steering on AB lines and curves. Off by default; refused without the
    // tractor's roll, RTK on both, or with Stanley (ImplementSteerService says why).
    private bool _implementSteerEnabled;
    public bool ImplementSteerEnabled
    {
        get => _implementSteerEnabled;
        set => SetProperty(ref _implementSteerEnabled, value);
    }

    // ... and the sections are switched and the coverage painted where its GPS puts the implement, turned about the pin
    // from the model's (Models.GPS.ImplementSectionPlacement), back to the model's when its GPS can't be trusted. Always, with
    // Implement GPS on (no setting of its own since 17 Dec 2026).

    // PGN 100, corrected position (Network IO, #337): sent on every fix to the module subnet
    // and to AgIO's loopback port, for seed monitors, rate controllers and GPS_Out. With it,
    // PGN 214 (speed, heading, fix quality) to AgIO's GPS loopback port for GPS_Out (#364).
    private bool _sendCorrectedPosition;
    public bool SendCorrectedPosition
    {
        get => _sendCorrectedPosition;
        set => SetProperty(ref _sendCorrectedPosition, value);
    }

    // NTRIP on/off (Network IO). Off: no connection to a caster at all, for work where
    // there is no mobile coverage and the connection would only keep retrying.
    private bool _ntripEnabled = true;
    public bool NtripEnabled
    {
        get => _ntripEnabled;
        set => SetProperty(ref _ntripEnabled, value);
    }

    // NTRIP profile per field (a loaded field switches the profile) instead of one profile
    // with a fallback service.
    private bool _ntripProfilePerField;
    public bool NtripProfilePerField
    {
        get => _ntripProfilePerField;
        set => SetProperty(ref _ntripProfilePerField, value);
    }

    private bool _ntripModeNoticeShown;
    public bool NtripModeNoticeShown
    {
        get => _ntripModeNoticeShown;
        set => SetProperty(ref _ntripModeNoticeShown, value);
    }

    // GPS Mode
    private bool _isDualGps;
    public bool IsDualGps
    {
        get => _isDualGps;
        set => SetProperty(ref _isDualGps, value);
    }

    private int _gpsUpdateRate = 10;
    public int GpsUpdateRate
    {
        get => _gpsUpdateRate;
        set => Set(ref _gpsUpdateRate, value);
    }

    private bool _useRtk = true;
    public bool UseRtk
    {
        get => _useRtk;
        set => SetProperty(ref _useRtk, value);
    }

    // Dual Antenna Settings
    private double _dualHeadingOffset = 0.0; // AgOpenGPS setGPS_dualHeadingOffset (#112)
    public double DualHeadingOffset
    {
        get => _dualHeadingOffset;
        set => Set(ref _dualHeadingOffset, value);
    }

    private double _dualReverseDistance = 0.25;
    public double DualReverseDistance
    {
        get => _dualReverseDistance;
        set => Set(ref _dualReverseDistance, value);
    }

    private bool _autoDualFix;
    public bool AutoDualFix
    {
        get => _autoDualFix;
        set => SetProperty(ref _autoDualFix, value);
    }

    private double _dualSwitchSpeed = 1.2;
    public double DualSwitchSpeed
    {
        get => _dualSwitchSpeed;
        set => Set(ref _dualSwitchSpeed, value);
    }

    // Single Antenna Settings
    private double _minGpsStep = 0.05;
    public double MinGpsStep
    {
        get => _minGpsStep;
        set => Set(ref _minGpsStep, value);
    }

    private double _fixToFixDistance = 0.5;
    public double FixToFixDistance
    {
        get => _fixToFixDistance;
        set => Set(ref _fixToFixDistance, value);
    }

    // GPS share of the IMU/GPS heading fusion, 0–1 (the web slider). AgOpenGPS default
    // 30% GPS = fusionWeight 0.06; see GpsHeadingFusionService.FusionShareToWeight (#112).
    private double _headingFusionWeight = 0.3;
    public double HeadingFusionWeight
    {
        get => _headingFusionWeight;
        set => Set(ref _headingFusionWeight, value);
    }

    private bool _reverseDetection = true;
    public bool ReverseDetection
    {
        get => _reverseDetection;
        set => SetProperty(ref _reverseDetection, value);
    }

    // Heading Source (0=GPS, 1=Dual, 2=IMU, 3=Fusion) - may not be needed with new layout
    private int _headingSource;
    public int HeadingSource
    {
        get => _headingSource;
        set => Set(ref _headingSource, value);
    }

    // RTK Monitoring
    private int _minFixQuality = 4;
    public int MinFixQuality
    {
        get => _minFixQuality;
        set => Set(ref _minFixQuality, value);
    }

    private bool _rtkLostAlarm = true;
    public bool RtkLostAlarm
    {
        get => _rtkLostAlarm;
        set => SetProperty(ref _rtkLostAlarm, value);
    }

    private int _rtkLostAction; // 0=Warn, 1=Pause AutoSteer, 2=Stop Sections
    public int RtkLostAction
    {
        get => _rtkLostAction;
        set => Set(ref _rtkLostAction, value);
    }

    private bool _rtkHold = true;
    /// <summary>
    /// Hold the line when RTK is lost (fork only): the step the receiver's position makes when it
    /// leaves RTK fixed is taken out for up to 3 minutes, and goes out gently when RTK fixed is
    /// back (<c>RtkLossHold</c>). Off: the new position is followed at once, as AgOpenGPS.
    /// </summary>
    public bool RtkHold
    {
        get => _rtkHold;
        set => SetProperty(ref _rtkHold, value);
    }

    private double _maxDifferentialAge = 5.0;
    public double MaxDifferentialAge
    {
        get => _maxDifferentialAge;
        set => Set(ref _maxDifferentialAge, value);
    }

    private double _maxHdop = 2.0;
    public double MaxHdop
    {
        get => _maxHdop;
        set => Set(ref _maxHdop, value);
    }

    // Module presence — which modules the user expects to be present.
    // Drives the aggregate Module-status indicator in the top status strip:
    //   Green  = every configured module currently OK
    //   Yellow = ≥1 configured module currently OK, ≥1 absent
    //   Red    = no configured module currently OK
    // Toggle UI ships with the Network panel (next commit); defaults make
    // first-launch behavior the same as the previous four-letter cluster.
    private bool _isGpsConfigured = true;
    public bool IsGpsConfigured
    {
        get => _isGpsConfigured;
        set => SetProperty(ref _isGpsConfigured, value);
    }

    private bool _isImuConfigured = true;
    public bool IsImuConfigured
    {
        get => _isImuConfigured;
        set => SetProperty(ref _isImuConfigured, value);
    }

    private bool _isAutoSteerConfigured = true;
    public bool IsAutoSteerConfigured
    {
        get => _isAutoSteerConfigured;
        set => SetProperty(ref _isAutoSteerConfigured, value);
    }

    private bool _isMachineConfigured = true;
    public bool IsMachineConfigured
    {
        get => _isMachineConfigured;
        set => SetProperty(ref _isMachineConfigured, value);
    }

    // Implement GPS receiver stream (0=Disabled, 1=GPS2 :2222, 2=GPS1 :2211, 3=Custom UDP port)
    private int _implementReceiverSource = 3;
    public int ImplementReceiverSource
    {
        get => _implementReceiverSource;
        set => Set(ref _implementReceiverSource, value);
    }

    private int _implementReceiverPort = 9990;
    public int ImplementReceiverPort
    {
        get => _implementReceiverPort;
        set => Set(ref _implementReceiverPort, value);
    }
}
