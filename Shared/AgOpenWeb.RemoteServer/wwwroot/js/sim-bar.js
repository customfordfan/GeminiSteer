// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0
//
// The simulator bar.

// ---- simulator bar ----
// Like every command, the bar's need control (an observer changes nothing, #397). Panel *visibility* is client-local
// (not the host's IsSimulatorPanelVisible); enabled/speed/
// steer are host state, mirrored back over the Status frame.
const SIM = {
  bar: document.getElementById('simbar'), launch: document.getElementById('sim-launch'),
  enable: document.getElementById('sim-enable'), tenx: document.getElementById('sim-10x'),
  steer: document.getElementById('sim-steer'), steerVal: document.getElementById('sim-steerval'),
  speedVal: document.getElementById('sim-speedval'), gps: document.getElementById('sim-gps'),
  drive: document.getElementById('sim-drive'),
  real: document.querySelector('#sim-real input'),
};
let _steerDragging = false;     // suppress state→slider sync while the user drags
// The steer slider stops at the tractor's lock (AutoSteer > Max Steer Angle), as the host's simulator does
// (GpsSimulationService.SteerLimit; fork only): it went to 40° whatever the tractor's own lock.
function simSteerLock() {
  const m = config && config.autosteer ? +config.autosteer.maxSteerAngle : NaN;
  return isFinite(m) && m >= 1 ? Math.min(m, 80) : 40;
}
function applySimSteerLock() {
  const lock = simSteerLock();
  if (+SIM.steer.max !== lock) { SIM.steer.max = lock; SIM.steer.min = -lock; }
  return lock;
}
// Sim-bar visibility is host-driven (PersistentAppState.SimulatorPanelVisible) so the
// choice persists across app restarts. Shown until the first Status frame arrives.
function applySimBarVisible() {
  const open = !statusBar || statusBar.simPanelVisible !== false;
  SIM.bar.classList.toggle('open', open);
  SIM.launch.classList.toggle('show', !open);
  // Fork Extras › SIM button on the map only while the simulator is on (css/fork-extras.css; fork only).
  SIM.launch.classList.toggle('sim-on', !!(statusBar && statusBar.simEnabled));
}
applySimBarVisible();
SIM.bar.addEventListener('pointerdown', e => e.stopPropagation()); // don't pan the map
SIM.launch.addEventListener('pointerdown', e => e.stopPropagation());
// Generic argless commands (data-cmd) — fire on pointerdown for snappy feel.
for (const b of document.querySelectorAll('#simbar button[data-cmd]')) {
  b.addEventListener('pointerdown', e => {
    e.preventDefault(); e.stopPropagation();
    transport.send(b.dataset.cmd);
  });
}
// Bench test: the simulator moves the real steering. The host keeps the choice (never saved,
// off again when the simulator is turned off or the steer module goes silent). Asked before it
// goes on; off at once.
SIM.drive.addEventListener('pointerdown', e => {
  e.preventDefault(); e.stopPropagation();
  if (statusBar && statusBar.simDrivesSteering) { transport.send('sim.driveSteering|0'); return; }
  showConfirm(tr('Move the real steering?'),
    tr('With this on, AutoSteer on the simulator makes the steer module turn the real wheels or motor. Use it for a bench test only, never on a tractor with the engine running. It goes off by itself when the simulator is turned off.'),
    () => transport.send('sim.driveSteering|1'));
});
// Steer slider → command-with-arg; optimistic local readout while dragging.
SIM.steer.addEventListener('input', () => {
  _steerDragging = true;
  const deg = parseFloat(SIM.steer.value);
  SIM.steerVal.textContent = deg.toFixed(1) + '°';
  transport.send('sim.setSteer|' + deg);
});
SIM.steer.addEventListener('change', () => { _steerDragging = false; });
// GPS button opens the SimCoords dialog (client-local open; OK sends sim.setCoords).
SIM.gps.addEventListener('pointerdown', e => {
  e.preventDefault(); e.stopPropagation();
  if (statusBar && statusBar.simEnabled) return; // disable the sim first
  openSimCoords();
});
document.getElementById('sim-close').addEventListener('pointerdown', e => {
  e.preventDefault(); e.stopPropagation(); transport.send('sim.togglePanel');
});
SIM.launch.addEventListener('pointerdown', e => {
  e.preventDefault(); e.stopPropagation(); transport.send('sim.togglePanel');
});
// Realistic roll, pitch and side draft (phase 7b): the host keeps the choice (not saved, off at every start) and every
// screen shows it from the Status frame.
// The box shows the tap at once and keeps it until the host's frame agrees, or for HOLD_TAP_MS if the host never does
// (not in control, the command lost): drawn from the last Status frame on every frame, it went back for a moment after
// each tap and came on again with the host's answer.
const HOLD_TAP_MS = 3000;     // as the Bar Buttons page's PENDING_MS; the steer box in Network IO uses it too
let simRealTapped = null;      // { on, at }: the value tapped, while the host's answer is awaited
SIM.real.addEventListener('change', () => {
  simRealTapped = { on: SIM.real.checked, at: performance.now() };
  transport.send('sim.realistic|' + (SIM.real.checked ? 1 : 0));
});
// What the box shows: the host's value, or the value just tapped while the host has not answered yet.
function simRealShown(hostOn) {
  if (simRealTapped && (simRealTapped.on === hostOn || performance.now() - simRealTapped.at > HOLD_TAP_MS)) simRealTapped = null;
  return simRealTapped ? simRealTapped.on : hostOn;
}
