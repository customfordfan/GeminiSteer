# Temporary tuning page and live feed

For the first field drives of steering the tractor for the implement (Network IO › *Temporary tuning page…*). Both are
to be removed once tuning is done. Not for upstream.

## Tuning page
Thirteen of the learning's numbers, changed by hand with − and + (`TemporaryTuning`, `Models/ImplementSteer`). With
nothing changed each is the built-in value, so the steering is the same. A change is refused with AutoSteer on, takes
effect at the next GPS fix with the steering's estimate started afresh (what was learned is kept), and is saved in
`<data folder>/ImplementSteer/temporary-tuning.json`.

## Live feed
Read-only. While on, every 15 s the app writes a new file `feed/<date>/<time>.csv` into a private GitHub repository:
`M` the numbers in force, `H` the column names, `R` one row per implement fix (the day file's columns without any
position or screen message), `L` once a second what the learning has worked out, `E` each stop. Without internet up to
about an hour is kept and sent later. Nothing is read back. The key is a GitHub fine-grained token for that one
repository (*Contents: read and write*), kept in `temporary-live-feed.json` in the same folder; it is never sent to a
page, logged or put in a bug report. Delete the key on GitHub when done.

## Removing
Delete `TemporaryTuning.cs`, `TemporaryTuningService.cs` and its tests, `js/temporary-tuning.js`,
`css/temporary-tuning.css`, this file, the `tt-*` markup in `index.html`, and every line marked `TEMPORARY`
(`grep -rn "TEMPORARY\|Retune\|\.Tune\b\|LearningNow\|RowMade\|TemporaryTuning" Shared`), then run
`Tools/i18n-extract.py`.
