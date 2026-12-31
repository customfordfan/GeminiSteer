// AgOpenWeb
// Copyright (C) 2024-2025 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AgOpenWeb.Models.Configuration;

/// <summary>
/// Vehicle physical configuration.
/// Replaces: Vehicle.cs, VehicleConfiguration.cs (physical parts)
/// </summary>
public class VehicleConfig : SettingsObject
{
    // Identity
    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    // Vehicle type
    private VehicleType _type = VehicleType.Tractor;
    public VehicleType Type
    {
        get => _type;
        set
        {
            if (Set(ref _type, value))
            {
                // Notify computed properties that depend on Type
                OnPropertyChanged(nameof(VehicleTypeDisplayName));
            }
        }
    }

    /// <summary>White: the vehicle's picture on the map as it is drawn.</summary>
    public const uint DefaultColor = 0xFFFFFF;
    private uint _color = DefaultColor;
    /// <summary>
    /// The vehicle's colour on the map (0xRRGGBB), saved with the vehicle profile: the body picture is
    /// drawn multiplied by it, as AgOpenGPS draws its body texture in setDisplay_colorVehicle (white,
    /// the default, leaves the picture as it is). Drawing only.
    /// </summary>
    public uint Color
    {
        get => _color;
        set => Set(ref _color, value);
    }

    private int _dualWheels;
    /// <summary>
    /// Dual wheels on the map (Vehicle > Wheels), saved with the vehicle profile: 0 single, 1 dual on the drive
    /// axle (a tractor's rear, a combine's front, both halves of an articulated tractor), 2 dual on both axles of a
    /// tractor (on a combine or an articulated tractor the same as 1). Drawing only:
    /// nothing in guidance or the tool's position reads it (fork only).
    /// </summary>
    public int DualWheels
    {
        get => _dualWheels;
        set => Set(ref _dualWheels, value);
    }

    private string _frontTyre = "", _rearTyre = "";
    /// <summary>
    /// The vehicle's front tyres as written on them (Vehicle > Wheels, "440/65R28"; a combine's drive wheels, an
    /// articulated tractor's front half), saved with the vehicle profile: the map draws them that wide and tall. "" (the default) draws the picture's own. Anything that is not a
    /// tyre size (<see cref="TyreSize.Normalise"/>) is "". Drawing only (fork only).
    /// </summary>
    public string FrontTyre
    {
        get => _frontTyre;
        set => SetProperty(ref _frontTyre, TyreSize.Normalise(value) ?? "");
    }

    /// <summary>The vehicle's rear tyres as written on them ("540/65R38"; a combine's steering wheels), as <see cref="FrontTyre"/>.</summary>
    public string RearTyre
    {
        get => _rearTyre;
        set => SetProperty(ref _rearTyre, TyreSize.Normalise(value) ?? "");
    }

    private string _importedPicture = "";
    /// <summary>
    /// The machine picture a user drew and imported that the map draws for this vehicle in place of the app's own
    /// (Vehicle › Imported drawing; the pack's id, <c>MachinePictureService</c>), saved with the vehicle profile. "" (the
    /// default) draws the app's own picture; anything that is not a pack's id is "". Drawing only (fork only).
    /// </summary>
    public string ImportedPicture
    {
        get => _importedPicture;
        set => SetProperty(ref _importedPicture, MachinePictures.MachinePictureInfo.IsPackId(value) ? value : "");
    }

    private double _cabWidth, _cabLength, _cabBack;
    /// <summary>
    /// A tractor's cab roof, outside edge to outside edge across (Vehicle > Cab roof, metres), saved with the vehicle
    /// profile: with <see cref="CabLength"/> also over 0 the map draws the roof that size, its back edge
    /// <see cref="CabBack"/> ahead of the rear axle. 0 (the default) draws the picture's own roof, which is 72 % of the
    /// track. Drawing only (fork only).
    /// </summary>
    public double CabWidth
    {
        get => _cabWidth;
        set => Set(ref _cabWidth, value);
    }

    /// <summary>The cab roof's length, front edge to back edge (metres); 0 the picture's own. See <see cref="CabWidth"/>.</summary>
    public double CabLength
    {
        get => _cabLength;
        set => Set(ref _cabLength, value);
    }

    /// <summary>The cab roof's back edge from the rear axle (metres, + ahead). See <see cref="CabWidth"/>.</summary>
    public double CabBack
    {
        get => _cabBack;
        set => Set(ref _cabBack, value);
    }

    /// <summary>The largest cab roof width and length, and how far its back edge may be from the rear axle (metres).</summary>
    public const double MaxCabSize = 5, MaxCabBack = 3;

    // Physical dimensions
    private double _wheelbase = 2.5;
    public double Wheelbase
    {
        get => _wheelbase;
        set
        {
            if (Set(ref _wheelbase, value))
            {
                OnPropertyChanged(nameof(MinTurningRadius));
            }
        }
    }

    private double _trackWidth = 1.8;
    public double TrackWidth
    {
        get => _trackWidth;
        set => Set(ref _trackWidth, value);
    }

    // Antenna position
    private double _antennaHeight = 3.0;
    public double AntennaHeight
    {
        get => _antennaHeight;
        set => Set(ref _antennaHeight, value);
    }

    private double _antennaPivot = 0.0;
    public double AntennaPivot
    {
        get => _antennaPivot;
        set => Set(ref _antennaPivot, value);
    }

    private double _antennaOffset = 0.0;
    public double AntennaOffset
    {
        get => _antennaOffset;
        set => Set(ref _antennaOffset, value);
    }

    // IMU position, same axes as the antenna: pivot = ahead of the rear axle (+), height =
    // above the ground, offset = right of the centreline (+). Sent to the modules in PGN 247
    // so a receiver's INS (UM981) or the steer firmware gets the IMU-to-antenna lever arm; a
    // remote IMU is often mounted low, away from the board (#387). All 0 = not entered.
    private double _imuPivot = 0.0;
    public double ImuPivot
    {
        get => _imuPivot;
        set => Set(ref _imuPivot, value);
    }

    private double _imuHeight = 0.0;
    public double ImuHeight
    {
        get => _imuHeight;
        set => Set(ref _imuHeight, value);
    }

    private double _imuOffset = 0.0;
    public double ImuOffset
    {
        get => _imuOffset;
        set => Set(ref _imuOffset, value);
    }

    // The tractor's hitch points, distances from the centre of the rear axle (ISO 11783-10: the
    // tractor's device reference point; its connectors). Kept positive, each in its own direction.
    //
    // Drawbar: the hitch pin, behind the axle. Trailing and TBT tools hang on it.
    private double _hitchLength = 1.8;
    public double HitchLength
    {
        get => _hitchLength;
        set => Set(ref _hitchLength, value);
    }

    // Rear 3-point hitch: the centre of the lower link points, behind the axle (ISO 11783-10's CRP
    // of a three-point hitch). Rear-fixed tools hang on it.
    private double _threePointHitchLength = 1.8;
    public double ThreePointHitchLength
    {
        get => _threePointHitchLength;
        set => Set(ref _threePointHitchLength, value);
    }

    // Front 3-point hitch: the centre of its lower link points, ahead of the axle. Front-fixed tools
    // hang on it; asked for only when a front tool is used.
    private double _frontHitchLength;
    public double FrontHitchLength
    {
        get => _frontHitchLength;
        set => Set(ref _frontHitchLength, value);
    }

    // ISO 11783 hitch/coupling type code on the tractor side (-1 = not available,
    // 0 = unknown/default, 1..10 = specific ISO coupling standards). Stored as the
    // ISO integer; the UI shows the text description. Informational metadata for now.
    private int _hitchType;
    public int HitchType
    {
        get => _hitchType;
        set => Set(ref _hitchType, value);
    }

    // Steering limits
    private double _maxSteerAngle = 35.0;
    public double MaxSteerAngle
    {
        get => _maxSteerAngle;
        set
        {
            if (Set(ref _maxSteerAngle, value))
            {
                OnPropertyChanged(nameof(MinTurningRadius));
            }
        }
    }

    private double _maxAngularVelocity = 35.0;
    public double MaxAngularVelocity
    {
        get => _maxAngularVelocity;
        set => Set(ref _maxAngularVelocity, value);
    }

    // Computed properties
    public double MinTurningRadius => Wheelbase / Math.Tan(MaxSteerAngle * Math.PI / 180.0);

    /// <summary>About how long the tractor is, bumper to hitch (metres): there is no setting for it, so it is the length
    /// the map draws the tractor at for its wheelbase.</summary>
    public double ApproximateLength => 1.75 * Wheelbase;


    /// <summary>
    /// Gets a user-friendly display name for the current vehicle type
    /// </summary>
    public string VehicleTypeDisplayName => Type switch
    {
        VehicleType.Harvester => "Harvester",
        VehicleType.FourWD => "Articulated",
        _ => "Tractor"
    };
}
