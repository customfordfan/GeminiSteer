# Upstream-ready changes

Every change in this fork is built so it can later go as a pull request to
AgOpenGPS-Official/AgOpenWeb. Before writing code, read and follow
[Docs/UPSTREAM_GUIDELINES.md](../../Docs/UPSTREAM_GUIDELINES.md): a feature in its own service,
`Area: what now holds` commits with tests and docs together, no Fork Extras switch for new
features, and the checklist at its end.

This holds for the whole project: every thread, every feature (T, 23 Dec 2026). The rules most easily broken:

- A feature's state and logic go in a service of its own that states its thread; `MainViewModel` does not grow,
  and no architecture or hot-path budget is raised to pass.
- Dependencies are injected: no new `ConfigurationStore.Instance` or `ApplicationState.Instance`.
- Work done at every GPS fix is a step of the GPS cycle and allocates nothing. It owns its state, takes declared
  inputs, hands on a declared output, and is named in the cycle's step list.
- Settings are written on the host loop only, never from the GPS cycle.
- Simulator-only code stays out of the paths a real drive goes through.
- A feature sent upstream is switched in `FeatureSwitches`; no second switch system.
- The page only draws and sends commands; it computes no guidance or geometry.
- A new setting has a rule in `SettingRules`: a bad value is refused, never clamped.
- A check on incoming data is an `IDataSensor` for the shared monitor. The app warns; it does not repair data.
- Switched off, a feature leaves the app doing exactly what it did.
- A fix has a unit test that fails without it; a feature has unit tests and a harness scenario.
- A whole feature in one PR, never mixed with another. PRs go to `develop`.
- Nothing is sent to the official repository unless T asks.
