// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Services.Extras;

/// <summary>
/// Whether this backend plans its U-turns with the search planner (fork only): decided once, the first time the planner
/// is asked for (when the GPS pipeline is made, after the settings are loaded), from Fork Extras › U-turns by the search
/// planner and <c>AGOPENWEB_FEATURES</c> (<see cref="AgOpenWeb.Models.ForkExtras.PlannerAtStart"/>), and kept for the
/// backend's life, so the pipeline and the Fork Extras service (the Hello frame's old-method bit) get the same answer
/// and a change on the page waits for the next start. Registered in <c>BackendServices</c>. Made once and never changed, so
/// any thread may read it.
/// </summary>
public sealed record UTurnPlannerAtStart(bool On);
