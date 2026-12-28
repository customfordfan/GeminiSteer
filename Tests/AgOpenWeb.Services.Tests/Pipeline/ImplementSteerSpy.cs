// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Services.Pipeline;

namespace AgOpenWeb.Services.Tests.Pipeline;

/// <summary>An implement steering that answers a known angle, with what each cycle gave it: the tests see which lines
/// the guidance hands it, that its angle is the one steered, and when the wheels stay the app's own steering's.</summary>
internal sealed class ImplementSteerSpy : IImplementLineSteering
{
    public double LineDeg = 1.25;
    public bool Wants { get; set; } = true;
    /// <summary>False: still coming onto the line, no answer.</summary>
    public bool Answers = true;
    public int LineCalls, AppCalls;
    public List<Vec3>? LastLine;
    public double LastAppDeg = double.NaN;

    public bool TrySteer(IReadOnlyList<Vec3> line, bool closed, bool sameWay, out double steerDeg)
    {
        LineCalls++;
        LastLine = new List<Vec3>(line);
        steerDeg = Answers ? LineDeg : 0;
        return Answers;
    }

    public void DrivenByTheApp(double steerDeg)
    {
        AppCalls++;
        LastAppDeg = steerDeg;
    }
}
