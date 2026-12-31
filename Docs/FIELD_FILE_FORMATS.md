# AgOpenWeb field and coverage file formats

As of 2026-10-01 (`develop`).

## 1. Purpose

AgOpenWeb no longer reads or writes AgOpenGPS field files. A field is now one `field.geojson` plus a few sidecar files, and a job's worked area (coverage) is stored as tiles. This doc is the spec for any program that reads or writes them:

- **A tool that only needs the field's outline** (a rate controller, a mapping or record-keeping tool): section 3, "Reading the boundary".
- **AgShare**, which must carry a whole field both ways: sections 2 to 6, and section 7, a checklist written for the developer's Claude session (hand it the whole doc as the spec).

- **One-way import:** AgOpenWeb imports AgOpenGPS files it finds in a field folder once, on open, then deletes them. It never writes AgOpenGPS formats.
- **No compatibility shims:** there is no installed base of older AgOpenWeb builds, so the formats below are the only ones to support.
- **Source of truth:** where this doc and the AgOpenWeb code disagree, the code wins. Section 7 lists the files to read.

## 2. Field folder layout

A field is a folder named after the field, under the user's Fields folder (default `Documents/AgOpenWeb/Fields/<field name>/`). Only `field.geojson` is required; every other file is optional and may be absent.

| File | Holds | Format | Handling (AgShare) |
| --- | --- | --- | --- |
| `field.geojson` | Origin, boundaries, headland polygon, tracks, flags, headland lines, background image placement | GeoJSON, WGS84 | Parse and carry every feature |
| `field.origin` | Copy of the origin, `lat,lon` with 8 decimals, invariant culture (e.g. `32.59058587,-87.18025540`) | Text, one line | Write with every field; AgOpenWeb uses it to recover a lost origin |
| `background.png` | Background (satellite) image | PNG | Carry |
| `contours.geojson` | Contour guidance strips | GeoJSON, WGS84 | Parse and carry |
| `recorded-paths.geojson` | Recorded paths for playback | GeoJSON, WGS84 | Parse and carry |
| `elevation.bin` | The ground under the tractor, a point every 0.61 m (fork only; section 4) | Binary, packed | Carry; parse to display |
| `elevation.csv` | The same as a table: AgOpenGPS's import, older builds, the official app | CSV | Parse and carry |
| `elevation-original.csv.gz` | The `elevation.csv` that was taken into `elevation.bin`, as it was (fork only) | CSV, gzip | Carry; nothing reads it |
| `elevation-unread.bin` | An `elevation.bin` that did not read whole, kept (fork only) | | Need not carry; nothing reads it |
| `HeadlandSegments.json` | Headland builder segments | JSON, plane metres | Carry as an opaque file |
| `TramConfig.json`, `TramSystems.json` | Tram line settings | JSON | Carry as opaque files |
| `UTurnSkip.json` | The U-turn skip button's mode and row count for this field | JSON | Carry as an opaque file |
| `ActiveTrack.txt` | The name of the track last chosen in this field, opened with it again | Text, one line | Carry |
| `PerImplement.json` | Each implement's own headland, U-turn skip choice and chosen line in this field, and which implement's the field's files hold (fork only; section 4) | JSON, plane metres | Carry as an opaque file |
| `agshare.txt` | The AgShare field GUID this folder came from or was uploaded to | Text, one GUID | Write on download |
| `jobs/<task>/job.json` | One job (work session) on the field | JSON | Parse and carry |
| `jobs/<task>/coverage/` | That job's worked area | Tiles (section 5) | Carry; decode to display |
| `jobs/<task>/strips.geojsonl` | Where each row of that job's implement worked (fork only; section 5) | GeoJSON, a feature a line | Parse or carry |

A folder may still contain AgOpenGPS files (`Field.txt`, `Boundary.txt`, `TrackLines.txt` and so on) until AgOpenWeb next opens it, at which point they are imported and deleted. AgShare should never write them into an AgOpenWeb field folder.

## 3. field.geojson

`field.geojson` is one GeoJSON `FeatureCollection`. Every feature has a `role` property that says which part of the field it is. Property names are camelCase, and the file is UTF-8, indented JSON.

### Coordinates

- Positions are WGS84 `[longitude, latitude]` in degrees, the GeoJSON order.
- Lines and polygons whose points carry a heading use `[longitude, latitude, heading]`. **The third value is a heading in radians, not an altitude**: 0 = north, clockwise, range 0 to 2π, computed as `atan2(ΔEasting, ΔNorthing)` to the next point (the heading of the segment starting there); the last point repeats the one before. This is not AgOpenGPS's convention, which averages each point's heading over its previous and next points.
- **Tracks:** AgOpenWeb writes this heading but works it out again from the points when it reads a track, so a writer may leave the third value out or use AgOpenGPS's convention. A reader should do the same rather than trust the stored value. Boundaries and headland lines are read as stored; a missing third value reads as heading 0.
- AgOpenWeb works internally in metres on a flat plane centred on the field origin. It converts with the projection below, so a round-trip through AgOpenWeb returns the same WGS84 within float precision. Use the same formulas if AgShare needs plane coordinates (it already does for uploads).

```math
\begin{aligned}
m_{lat} &= 111132.92 - 559.82\cos 2\varphi_0 + 1.175\cos 4\varphi_0 - 0.0023\cos 6\varphi_0 \\
m_{lon}(\varphi) &= 111412.84\cos\varphi - 93.5\cos 3\varphi + 0.118\cos 5\varphi \\
N &= (\varphi - \varphi_0)\, m_{lat} \qquad E = (\lambda - \lambda_0)\, m_{lon}(\varphi)
\end{aligned}
```

φ₀ and λ₀ are the origin's latitude and longitude; φ and λ the point's, in degrees (cosines take radians). Longitude scale uses each point's own latitude, not the origin's.

### Reading the boundary

A tool that needs only the field's outline reads two roles and can ignore the rest:

- the feature with `"role": "outer-boundary"` (none or one): the field's edge, a Polygon with one closed ring;
- every feature with `"role": "inner-boundary"`: holes in the field (a pond, a building, a tree). `atObstacle` says what the tractor does there.

Their points are `[longitude, latitude, heading]`: drop the third value, which is a heading in radians, not an altitude (a generic GeoJSON to KML conversion would write it as one). There is no other projection to undo; the coordinates are WGS84 as they stand.

### Feature roles

| Role | Geometry | Count | Properties |
| --- | --- | --- | --- |
| `metadata` | Point at the origin | Exactly 1, first | `formatVersion`, `name`, `originLatitude`, `originLongitude`, `convergence`, `areaHectares`, `createdDate`, `lastModifiedDate` |
| `outer-boundary` | Polygon, 1 ring, closed, with headings | 0 or 1 | `isDriveThrough`, `isHard`, `areaHectares` |
| `inner-boundary` | Polygon, as above | 0 or more | `atObstacle`, `isDriveThrough`, `isHard`, `isLow`, `areaHectares`, `circleCenter`, `circleDiameter` |
| `headland` | Polygon, as above | 0 or 1 | `isDriveThrough`, `isHard`, `areaHectares` (only geometry is read) |
| `track` | LineString with headings, ≥ 2 points | 0 or more | `name`, `trackType`, `isClosed`, `noPassOffset`, `nudgeDistance`, `isVisible`, `passWidth` and `nudge` (optional) |
| `flag` | Point `[lon, lat]` | 0 or more | `name`, `color`, `id`, `notes` (optional) |
| `headland-line` | LineString with headings | 0 or more | `name`, `moveDistance`, `mode`, `aPointIndex` |
| `background-image` | Polygon: image corners NW, NE, SE, SW, NW | 0 or 1 | `image` (file name, normally `background.png`); optional `mercatorMinX`, `mercatorMaxX`, `mercatorMinY`, `mercatorMaxY` |

Property details:

- **`originLatitude` / `originLongitude`:** the plane origin. They are authoritative; the Point geometry repeats them. **Never change the origin of an existing field**: coverage tiles (section 5) are stored in plane metres from this origin, so moving it shifts all worked area.
- **`convergence`:** carried over from AgOpenGPS `Field.txt`; normally 0. Preserve it.
- **Dates:** ISO 8601 round-trip format with offset, e.g. `2026-09-22T13:27:47.7408110-05:00`.
- **`areaHectares`:** informational, written by AgOpenWeb, ignored on read.
- **`isHard`:** hard boundary (autosteer stops at it). **`isDriveThrough`:** an inner boundary the tractor may drive through.
- **`isLow`** (inner boundaries only; fork only): a low obstacle, a ditch or a drain. Written for every inner boundary, true only with `isHard` true: a low obstacle is hard for the tractor, whose wheels always keep out of it, and so a reader that does not know `isLow` keeps everything out of it. Only an implement whose tool profile passes over low obstacles may go over it. Read as low only with `isHard` true: an obstacle another program made soft is soft. Set in the boundary list (Hard, Low, Soft).
- **`atObstacle`** (inner boundaries only): `"turn"` (a U-turn before it, the default, as AgOpenGPS's Drive thru = No), `"goRound"` (the tractor goes round it, tractor and implement outside it) or `"driveThrough"` (no turn, as `isDriveThrough: true`). Chosen in the boundary list. `isDriveThrough` is still written, true exactly for `driveThrough`; a file without `atObstacle` is read from `isDriveThrough` (true = `driveThrough`, else `turn`).
- **`circleCenter`**, **`circleDiameter`** (inner boundaries only, together or not at all): a round obstacle, such as a tree. `circleCenter` is `[lon, lat]`, `circleDiameter` metres (0.5 to 100). The geometry is still written: a regular 24-sided polygon round the centre whose sides touch the circle, so all of the circle is inside it. A reader that does not know circles uses the polygon. On reading, the circle is kept only while the polygon is still that circle's (24 corners in turn round it, either way, each within 5 cm of where the circle puts one); a polygon edited in another program keeps its shape and loses the circle.
- **`trackType`:** integer. `2` AB line (2 points, infinite extension), `4` curve, `8` boundary outer, `16` boundary inner, `32` boundary curve, `64` water pivot, `128` recorded path, `256` contour, `512` individual finite row path (open, driven directly with no parallel pass offset, nudge, or U-turn; optional SureTrack properties `rowSetId`, `rowSetName`, `rowSpacing`, `sourcePassIndex`, `rowIndexInPass`, and `rowsInPass`, how many rows the implement that made the pass has, left out when not known; with `rowSpacing` it says how far the row lay from the implement's middle). Unknown values read as `2`. AgShare's AB and curve lines map to `2` and `4`.
- **`isClosed`:** the curve is a loop. **`noPassOffset`:** don't offset this track by pass width. **`nudgeDistance`:** metres, signed. **`isVisible`:** defaults to `true` when absent.
- **`nudgeDistance`** is where the track was left, metres, + right of A→B: the pass worked times the pass width (the implement's width less its overlap) plus the operator's nudge. **`passWidth`** (fork only; written once known, over 0.1 m and under 1000 m): the pass width, metres, it was counted in. A reader splits `nudgeDistance` into pass and nudge in that width; read in another width (the next day's implement), the remainder is not the nudge (a track left on pass -16 with an 8 m boom, -128, read with a 3 m drill was pass -43 and a nudge of +1 m nobody made). Without `passWidth` (AgOpenGPS, other programs, older files) AgOpenWeb takes the width in use when `nudgeDistance` is a whole number of its passes, else the widest of its tool profiles' pass widths it is a whole number of (a track saved with an 8 m sprayer and opened with a 2.956 m drill), else it reads it in the width in use; the next save writes the width it took. **`nudge`** (fork only; written with `passWidth`, under 1000 m either way, and read only beside it; a `passWidth` or a `nudge` outside those bounds is neither written nor read): the nudge, metres, + right of A→B, that `nudgeDistance` holds. One number cannot tell a nudge of half a pass or more from the nudge the other way on the next pass (12 m with an 8 m pass width is pass 1 and +4 m, or pass 2 and -4 m): the same lines with that width, lines 1 m apart with a 3 m one. A reader takes the pass as (`nudgeDistance` - `nudge`) / `passWidth` when that is a whole number, else splits `nudgeDistance` as above (a program that wrote `nudgeDistance` and left `nudge` as it was).
- **Flag `color`:** `0` red, `1` green, `2` yellow, `3` blue, `4` orange, `5` purple, `6` cyan, `7` pink, `8` white, `9` black. **`id`:** the flag's unique number.
- **`headland-line`:** headland guidance paths built from the boundary. `moveDistance` in metres; `mode` and `aPointIndex` are AgOpenWeb builder state, preserve them as read.
- **`headland`:** a headland polygon kept with the boundary: an import's (AgOpenWeb's ISO-XML import writes the task's headland here), or another tool's. When the operator makes or removes the headland in the Field Builder, the `headland` feature is removed and the `headland-line` features (or none) are the field's headland.
- **Mercator bounds:** EPSG:3857 metres of the image, present only when the image was captured from a web-map tile service.

A reader must ignore roles and properties it doesn't know, and a writer must keep them: AgOpenWeb saves each part on its own and leaves other features untouched, and writes a part's properties it doesn't read back as they were (a newer build's, another tool's). Members of a feature other than `type`, `geometry` and `properties` (an `id`, a `bbox`) are kept on the features AgOpenWeb doesn't rewrite; new data goes in `properties`.

### Format version

- **`formatVersion`:** integer, on the `metadata` feature; a file without one is version `1`. This document describes version `1`.
- **Adding** a role or a property does not change the version: an older reader ignores it and keeps it.
- **The version goes up** only when a change alters what something already in the file means (a property's unit or reference point, a role's geometry). Such a change says here how the earlier version is read.
- **A file in a newer version than the reader knows** is read as far as it understands it and is never written: AgOpenWeb opens such a field, tells the operator that changes to its boundaries, tracks, flags and headland are not saved, and writes nothing to its `field.geojson`. Another tool should do the same.

### Example

The metadata and boundary come from a real field (ring shortened to 3 points); the track and flag are illustrative:

```json
{
  "type": "FeatureCollection",
  "features": [
    {
      "type": "Feature",
      "geometry": { "type": "Point", "coordinates": [-87.1802554, 32.59058587] },
      "properties": {
        "role": "metadata",
        "formatVersion": 1,
        "name": "Test1",
        "originLatitude": 32.59058587,
        "originLongitude": -87.1802554,
        "convergence": 0,
        "areaHectares": 82.80888807535,
        "createdDate": "2026-09-22T13:27:47.7408110-05:00",
        "lastModifiedDate": "2026-09-22T13:27:47.7408110-05:00"
      }
    },
    {
      "type": "Feature",
      "geometry": { "type": "Polygon", "coordinates": [[
        [-87.18839000187572, 32.590196004348584, 1.5751224095689045],
        [-87.1878596212259, 32.59019406190269, 1.5751224095689045],
        [-87.18839000187572, 32.590196004348584, 1.5751224095689045]
      ]] },
      "properties": { "role": "outer-boundary", "isDriveThrough": false, "isHard": false, "areaHectares": 82.80888807535 }
    },
    {
      "type": "Feature",
      "geometry": { "type": "LineString", "coordinates": [
        [-87.1880, 32.5900, 0.0],
        [-87.1880, 32.5950, 0.0]
      ] },
      "properties": { "role": "track", "name": "AB 0", "trackType": 2, "isClosed": false, "noPassOffset": false, "nudgeDistance": 0, "isVisible": true }
    },
    {
      "type": "Feature",
      "geometry": { "type": "Point", "coordinates": [-87.1850, 32.5920] },
      "properties": { "role": "flag", "name": "Rock", "color": 0, "id": 1, "notes": "big one" }
    }
  ]
}
```

## 4. Sidecar files

These sit beside `field.geojson` so that data appended while driving never rewrites the field file. All coordinates convert through the origin in `field.geojson`. Each is optional; a missing file means no data.

- **`contours.geojson`:** a FeatureCollection of LineStrings `[lon, lat, heading]`, each with `"role": "contour"` and no other properties. One feature per finished contour strip, appended as strips finish.
- **`recorded-paths.geojson`:** a FeatureCollection of LineStrings `[lon, lat, heading]`, each with `"role": "recorded-path"`. The path in use has `"current": true` and no name; saved paths have a `name` instead. Per-vertex arrays in properties, one entry per coordinate: `speeds` (km/h, minimum 1.0) and `autoSteer` (booleans: section master on at that point). The file is deleted when it has no features.
- **`elevation.bin`** (fork only): the ground under the tractor, a point every 0.61 m driven, RTK fixed only, never from the simulator; about three bytes a point. All numbers little endian. The header is the 7 ASCII bytes `AOWGRND` and a version byte, 1. Then blocks, one after another: type (1 byte), length of the content (4 bytes, signed), the content, and the CRC-32 (IEEE, as in gzip; 4 bytes) of type, length and content together. The first block that does not read ends the file (a save cut short by a power cut); the next save goes in its place.
  - **Whole numbers** in the contents are zigzag varints: `(n << 1) ^ (n >> 31)` in groups of 7 bits, the lowest first, the top bit set on every byte but the last.
  - **Type 1, points**, compressed with raw DEFLATE: the count, then one column after another for all points: session number, easting, northing, height (whole centimetres on the field's plane), heading, roll, pitch (tenths of a degree; roll + right side down, pitch + nose up; 20000 is no reading). Each value is written as its difference from the one before (the first from 0), easting and northing as the change of that difference. A session is one time the field was driven, 1 to 65535.
  - **Type 2, points taken out**: the same with only the first four columns. Each names points of earlier blocks by session, easting, northing and height; they are the ground no longer (it changed). A point in a later block with the same four numbers is there again.
  - **Type 3, a session's height shift**: the session number and the millimetres its heights read above the older ones'. The heights in the file are as logged, the shift not taken off.
  - A file of more than 400 blocks is written again as few when the field opens (aside, then put in its place whole); past 1.5 million points every other point on smooth ground is left out then.
- **`elevation.csv`:** UTF-8 without a byte-order mark. Header `latitude,longitude,elevation,fixQuality,easting,northing,heading,roll,pitch`, then one row per sample, from the tractor's receiver only (never an implement's). This fork writes it no more in a field folder: one found there is read once into `elevation.bin` (its rows with `fixQuality` 4; a row more than 20 m from the one before starts another session) and kept as `elevation-original.csv.gz`; *Export Elevation* makes the same table to download. Each row is **the ground under the tractor**: the antenna taken back down the tractor's own up axis by the antenna height, through the roll and the pitch, so latitude, longitude, easting, northing and elevation (metres) are all the ground's, not the antenna's. Easting and northing are plane metres; **heading, roll and pitch here are degrees**, unlike the radians in the GeoJSON files (roll + right side down, pitch + nose up; a roll or pitch that is no reading, over 45° or not a number, is written and used as 0). A row with an **empty `pitch` cell is older**: written before the column, it is the antenna's place less its height straight down. AgOpenWeb reads it corrected from its own roll with pitch 0 and the antenna height in use, and marks it as older. A row whose **`pitch` cell is `agopengps`** was imported from AgOpenGPS's `Elevation.txt`: its easting and northing are AgOpenGPS's fix, already moved sideways by the roll when it read one (the antenna's place when it read none); its elevation the antenna's less the antenna height straight down; its heading converted to degrees (AgOpenGPS writes radians); its roll `NaN` where AgOpenGPS read none (88888). AgOpenWeb reads it with its place as it is, its height brought down the tilted axis, no pitch, and no roll where none was read (nor in a file whose every roll is 0). Older rows that AgOpenGPS wrote, imported before this mark, are told by their headings (all within one turn of radians, passes driven more than one way) and read the same.
- **`PerImplement.json`** (fork only): what each implement (a tool profile, by its name, matched ignoring case) keeps of its own in the field. `fieldHolds` names the implement whose headland, skip and line the field's own files (`HeadlandSegments.json` and the `headland-line` features, `UTurnSkip.json`, `ActiveTrack.txt`) hold now. Under `implements.<name>`: `headland` holds the implement's copy (`segments` as in `HeadlandSegments.json`, `line` as `[easting, northing, heading]` in plane metres, heading in radians, and `distance`, the headland line's distance in metres); `uTurnSkip` its skip choice as in `UTurnSkip.json` (`mode`, `rows`); `chosenLine` the name of its chosen track, null for none. A key that is not there is nothing kept yet; with no `fieldHolds` the field's files are no implement's in particular (the extra switched off with the field open). A `headland` that does not read whole (no `segments`, or a segment or a point that does not read) is read as none kept. The field's own files always hold the ones in use, so a reader that does not know this file reads those. Keys a reader does not know are kept when the file is written again.
- **`background.png`:** the background image, placed by the `background-image` feature in `field.geojson`. The `image` property names the file, so a reader should use it rather than assume `background.png`.

All GeoJSON headings are radians, as in section 3.

## 5. Coverage tiles

A job's worked area is stored as square binary tiles on the field's plane grid: a 1-bit "covered" layer at 0.1 m that AgOpenWeb uses for section control, plus a coloured display layer. Only tiles that contain coverage exist as files.

```text
<field>/jobs/<task>/
  job.json
  strips.geojsonl         where each row worked (fork only)
  coverage/
    manifest.json         written last; switches the display folder
    d/<tx>_<ty>.tile      detection: 1024 x 1024 cells at 0.1 m (102.4 m square)
    s<µm>/<tx>_<ty>.tile  display: 256 x 256 RGB565 pixels at the display cell size
```

### job.json

CamelCase JSON: `schemaVersion` (1), `id` (GUID), `fieldName`, `taskName` (same as the folder name; this build writes it without `< > : " / \ | ? *` or control characters, which become `-`, at most 100 characters long, without a dot or space at the end, and with a `_` in front of a Windows device name such as `CON` or `COM1`, so the folder is the same on every system), `workType`, `notes`, `startedAt`, `endedAt`, `lastOpenedAt` (ISO 8601), `status` (`"InProgress"`, `"Done"` or `"Abandoned"`), `distanceTraveledMeters`, `areaWorkedHectares`, `uTurnCount`, and in this fork `workSeconds` and `workPaintedSqM` (the job's pace: seconds of work, the tractor moving on or near the field, and the ground painted in them, m²; the time left is worked out from them, `JobPace`) and `sectionsOnSeconds` (seconds with at least one section on; the field card shows it and `workSeconds` as hours and minutes). A `jobs/<task>/` folder without `job.json` is not listed as a job.

`rig` (in `job.json`, optional; absent in jobs saved before it was kept): the machine the job was worked with, a copy of the profiles, not their names only, kept up to date while the job is open. As ISO 11783-10, each part is measured from the connector it hangs on, in metres, distances positive in their own direction:

- `vehicle`: `profileName`, `type` (`"Tractor"`, `"Harvester"`, `"Articulated"`), `hitchType` (ISO 11783 coupling type, DDI 157: -1 not available, 0 unknown), and its connectors from the rear axle: `drawbarHitch` and `rearThreePointHitch` (the centre of the lower link points) behind it, `frontThreePointHitch` ahead of it (0: none set).
- `tools`: the tools in order from the vehicle. Each has `profileName`, `connector` (`"RearThreePoint"`, `"Drawbar"`, `"FrontThreePoint"` on the vehicle, or `"PreviousTool"`: the rear connector of the tool before it), `mount` (`"FrontFixed"`, `"RearFixed"`, `"Trailing"`, `"TBT"`), `hitchType`, then its distances from its connector: `workingPointFromHitch` (a fixed tool; negative is on the vehicle's side of the connector), `trailingHitchLength` (a trailed tool: connector to its wheels), `tankTrailingHitchLength` (TBT: connector to the tank's wheels), `trailingToolToPivotLength` (its wheels to the working point, + behind), and `offset` (working point to the right of the vehicle's centre line), `length`, `width`, `sectionWidths` (left to right), `rearConnectorFromHitch` (its own rear connector behind its connector, for a tool hung behind it; absent when it has none). A distance the tool's `mount` doesn't use is 0.

AgOpenWeb works with one tool and writes a chain of one; a reader should accept more. A job reopened in AgOpenWeb gets the machine loaded then.

`schemaVersion` follows the rules of `formatVersion` (section 3): members a reader doesn't know are kept by a writer, and the version goes up only for a change of meaning. A job whose `job.json` or coverage `manifest.json` is in a newer version than the reader knows is listed, but its coverage is not read and nothing is written to the job (AgOpenWeb tells the operator to start a new job). A `status` the reader doesn't know reads as `"InProgress"`.

### strips.geojsonl

Fork only. The lines a later implement is steered along (SureTrack). One GeoJSON `Feature` a line, only ever added to as passes are finished: a `LineString` (longitude, latitude, 9 decimals) for each row of the implement on one pass, in the order it was driven, while that row's section was on. A row is placed where the implement's own receiver measured it, or, with Implement GPS off or a tool that is not trailed, beside the tractor's pivot by the section's sideways place (never a calculated implement position; while the receiver of a trailed implement is meant to be followed and is not, no row is written). The points are not evenly spaced: those a straight line passes within 1 mm of are left out. `properties`: `run` (one opening of the job, unique) and `pass` (its number in that run, from 1), `row` (its place on the implement from the left, from 0), `rows` (the implement's), `spacing` (metres between rows), `rowsPerSection`, `right` and `ahead` (metres: how far the rows were set right of, and ahead of, the places the sections give them). A row broken by a section switched off is several lines with the same `run`, `pass` and `row`. A line that does not read (cut by a power cut) is left out. A job without the file was worked before it was kept, or has nothing worked; deleting the applied area deletes it.

### manifest.json

PascalCase JSON. A previous good copy is kept as `manifest.json.bak`.

```json
{
  "SchemaVersion": 1,
  "DisplayCellSize": 0.35,
  "TotalWorkedArea": 412345.6,
  "MinE": -812.4,
  "MaxE": 655.0,
  "MinN": -301.7,
  "MaxN": 488.2
}
```

- `DisplayCellSize`: metres per display pixel. It names the display folder: `s` + round(cell × 10⁶), e.g. 0.35 m → `s350000`.
- `TotalWorkedArea`: square metres.
- `MinE` … `MaxN`: the coverage grid's bounds in plane metres. A manifest is valid only if `SchemaVersion` is 1, `DisplayCellSize` > 0, `MaxE` > `MinE` and `MaxN` > `MinN`. A manifest (or its `.bak`) with a higher `SchemaVersion` is a newer format, not damage: it is never set aside, and the coverage folder is neither read nor written.

### Tile addressing

All coordinates are plane metres from the field origin (section 3), with E east and N north.

|  | Detection (`d/`) | Display (`s<µm>/`) |
| --- | --- | --- |
| Cell | `cellE = floor(E / 0.1)`, `cellN = floor(N / 0.1)` | `px = floor(E / DisplayCellSize)`, `py` likewise |
| Tile key | `tx = cellE >> 10`, `ty = cellN >> 10` | `tx = px >> 8`, `ty = py >> 8` |
| Cell in tile | `x = cellE - tx*1024`, `y = cellN - ty*1024` | `x = px - tx*256`, `y = py - ty*256` |
| Row layout | Row `y` (0 = south) is 128 bytes; cell `x` is bit `x % 8` (LSB first) of byte `y*128 + x/8` | Row `y` (0 = south) is 256 little-endian u16; pixel at index `y*256 + x` |
| Value | 1 = covered | RGB565 colour; 0 = not covered |
| Raw payload size | 131,072 bytes | 131,072 bytes |

Tile keys can be negative (`-3_2.tile`): `>>` is an arithmetic shift, so use floor division, not truncation.

### Tile file format

Little-endian. A 32-byte header, then the payload.

| Offset | Type | Field |
| --- | --- | --- |
| 0 | u32 | Magic `0x54564F43` (bytes `C O V T`) |
| 4 | u8 | Version, 1 |
| 5 | u8 | Layer: 0 detection, 1 display |
| 6 | u8 | Encoding: 0 raw, 1 RLE |
| 7 | u8 | Reserved, 0 |
| 8 | i32 | `tx`, must match the file name |
| 12 | i32 | `ty`, must match the file name |
| 16 | f64 | Cell size in metres (0.1 for detection) |
| 24 | u32 | Payload length in bytes |
| 28 | u32 | CRC-32 (IEEE 802.3, as zlib) of the payload |

RLE payloads are records of `[run: u16][value]`, where the value is one byte for detection and one u16 for display; runs longer than 65,535 are split. The writer picks whichever of raw or RLE is smaller. The runs must expand to exactly the raw size.

### Reading and writing rules

- **Readers** skip any tile that fails the magic, version, layer, name/header match, length or CRC check. They lose that tile, not the job.
- **No manifest:** AgOpenWeb rebuilds one from the detection tile names. With no display tiles, it redraws the display layer from detection in one colour, so a writer can produce detection tiles only.
- **Writers:** write each tile to `<name>.tmp`, flush, then rename over the target. Write all tiles first and `manifest.json` last. Delete tiles that no longer hold coverage.
- **Cleared job:** an empty coverage is a manifest with no tile files; delete the old tiles rather than leaving them.
- **Display colours:** each section's colour converted with `((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3)`. Pure black would encode as 0 and read as uncovered.

For showing coverage on a web map, decode the detection layer (or the display layer for colour), then project each cell's corners from plane metres to WGS84 with the section 3 formulas.

## 6. Mapping to AgShare and AgOpenGPS

AgOpenWeb's current AgShare client uploads this payload (`AgShareUploaderService.cs`) and builds `field.geojson` from the same shape on download. The table shows where each AgShare field lands.

| AgShare field | field.geojson | Notes |
| --- | --- | --- |
| `name` | `metadata.name` | The folder name is the field name too |
| `origin.latitude`, `origin.longitude` | `metadata.originLatitude`, `originLongitude` | Keep as is; also write `field.origin` |
| `convergence` | `metadata.convergence` | Usually 0 |
| `boundary.outer` | `outer-boundary` ring | Close the ring; compute headings |
| `boundary.holes[]` | `inner-boundary` rings | `isDriveThrough` true; `isHard` true, as every obstacle made or imported in AgOpenWeb (AgShare carries no hardness); a re-download keeps the choice and Hard of a hole that is still there |
| `abLines[]` with `type: "AB"` | `track`, `trackType: 2`, 2 points | Both points carry the line's heading |
| `abLines[]` with `type: "Curve"` | `track`, `trackType: 4`, N points | Heading per point, to the next point |
| Field GUID | `agshare.txt` | One line, the GUID |
| `isPublic`, `sourceId` | Not stored | AgShare-side only |

Not carried by AgShare today, and required (AgShare must carry all of them): headland polygon, flags, headland lines, background image, contours, recorded paths, elevation, jobs and coverage, and the per-track `isClosed`, `noPassOffset`, `nudgeDistance`, `isVisible`; in this fork also the U-turn skip choice (`UTurnSkip.json`), each implement's own (`PerImplement.json`) and the line chosen (`ActiveTrack.txt`): a field downloaded opens in Normal with no line chosen.

| Part | Source in the field folder | Parse or carry |
| --- | --- | --- |
| Track settings `isClosed`, `noPassOffset`, `nudgeDistance`, `isVisible`, and track types other than AB and curve | `track` features | Parse |
| Boundary flags `isHard`, `isDriveThrough`, `atObstacle` | Boundary features | Parse |
| Headland polygon | `headland` feature | Parse |
| Flags | `flag` features | Parse |
| Headland lines | `headland-line` features | Parse |
| Background image | `background-image` feature + the PNG it names | Parse placement, carry image |
| Contours | `contours.geojson` | Parse |
| Recorded paths | `recorded-paths.geojson` | Parse |
| Elevation log | `elevation.csv`; in this fork `elevation.bin` | Parse; or carry `elevation.bin` as an opaque file |
| Jobs | `jobs/<task>/job.json` | Parse |
| Coverage | `jobs/<task>/coverage/` | Carry; decode to display |
| A job's strips | `jobs/<task>/strips.geojsonl` | Parse, or carry as an opaque file |
| Headland builder and tram settings | `HeadlandSegments.json`, `TramConfig.json`, `TramSystems.json` | Carry as opaque files |
| U-turn skip mode and row count | `UTurnSkip.json` | Carry as an opaque file |
| Each implement's own headland, U-turn skip and chosen line | `PerImplement.json` | Carry as an opaque file |

The simplest lossless design is to store each uploaded field folder's files as they are, and parse them for AgShare's own map, search and listing. Storing `field.geojson` whole also keeps feature roles and properties that a future AgOpenWeb adds. Ask the developer before choosing between that and a field-by-field API.

AgOpenWeb's AgShare client (`Shared/AgOpenWeb.Services/AgShare/`) sends only the payload above today. It will be updated to send and receive the full field once AgShare's API for it exists.

For reference, the AgOpenGPS files AgOpenWeb imports, and where they go:

| AgOpenGPS file | AgOpenWeb |
| --- | --- |
| `Field.txt` | `metadata` feature (origin, convergence) |
| `Boundary.txt` | `outer-boundary`, `inner-boundary` |
| `Headland.Txt` | `headland` |
| `TrackLines.txt`, `ABLines.txt` | `track` features |
| `Flags.txt` | `flag` features |
| `Headlines.txt` | `headland-line` features |
| `BackPic.txt` + `BackPic.png` | `background-image` feature + `background.png` |
| `Contour.txt` | `contours.geojson` |
| `RecPath.txt`, `*.rec` | `recorded-paths.geojson` |
| `Elevation.txt` | `elevation.csv`; in this fork then `elevation.bin` |
| `Sections.txt` | Coverage tiles |
| `TramLines.txt` | Dropped (tram lines are regenerated) |

## 7. Instructions for AgShare's Claude

You are updating AgShare to exchange fields with AgOpenWeb. Treat sections 2 to 6 as the spec, and the AgOpenWeb source files below as the reference implementation when anything is unclear. Ask the developer before changing AgShare's own API or storage.

### Checklist

- [ ] Design AgShare's storage and API to carry a whole field: every file in section 2's table, including `jobs/` with its coverage tiles. Agree the shape with the developer first.
- [ ] Export: write a complete field folder: `field.geojson` (`metadata` first, then every feature), `field.origin`, `agshare.txt`, the sidecar files, the background image, the opaque JSON files and `jobs/`.
- [ ] Import: read `field.geojson` by `role` and keep every feature, including roles and properties AgShare doesn't use.
- [ ] Parse and display boundaries, headland polygon, tracks, flags, headland lines, background image, contours, recorded paths and elevation.
- [ ] Decode coverage tiles to show each job's worked area (section 5), and list jobs from `job.json`.
- [ ] Use the section 3 projection wherever AgShare converts between WGS84 and plane metres, so values match AgOpenWeb exactly.
- [ ] Write headings (radians, 0 = north, clockwise) as the third coordinate of boundary rings, tracks, headland lines, contours and recorded paths.
- [ ] Tests: round-trip a full field folder (AgOpenWeb files → AgShare → files) and check every file comes back equivalent, coordinates within 1e-9 degrees and tiles byte-identical once decoded; decode a tile with a hand-built RLE payload and check its CRC.

### Validation and edge cases

- Exactly one `metadata` feature; reject the file without it.
- Polygons: read ring 0 only, need at least 3 points, and drop a closing point that repeats the first (within 1 mm in plane metres). Write rings closed.
- Tracks need at least 2 points. AB lines are exactly 2 points; their extension past the points is implied.
- Treat the third coordinate as a heading, never as altitude. Generic GeoJSON tools will show it as Z.
- Numbers are invariant culture (`.` decimal separator) everywhere, including `field.origin` and `elevation.csv`.
- Never change `originLatitude`/`originLongitude` of a field that has jobs: coverage is anchored to it.
- Don't write AgOpenGPS files into an AgOpenWeb field folder; AgOpenWeb would import and delete them on open, replacing newer data.
- Write files through a temp file and rename, as AgOpenWeb does, so a field being opened never sees a half-written file.

### Reference source (AgOpenWeb, `develop` branch)

Repository: [AgOpenGPS-Official/AgOpenWeb](https://github.com/AgOpenGPS-Official/AgOpenWeb).

| File | What it defines |
| --- | --- |
| `Shared/AgOpenWeb.Models/GeoJson/GeoJsonModels.cs` | Role names and property keys |
| `Shared/AgOpenWeb.Services/GeoJson/GeoJsonFieldService.cs` | `field.geojson` read and write |
| `Shared/AgOpenWeb.Services/GeoJson/GeoJsonFieldService.Sidecars.cs` | `contours.geojson`, `recorded-paths.geojson` |
| `Shared/AgOpenWeb.Models/Base/LocalPlane.cs` | WGS84 ↔ plane projection |
| `Shared/AgOpenWeb.Models/Track/Track.cs` | `TrackType` values |
| `Shared/AgOpenWeb.Models/Field/Flag.cs` | Flag colours |
| `Shared/AgOpenWeb.Services/Fields/GroundFile.cs` | `elevation.bin` |
| `Shared/AgOpenWeb.Services/ElevationLogService.cs` | `elevation.csv` |
| `Shared/AgOpenWeb.Services/Fields/JobJsonService.cs` | `job.json` |
| `Shared/AgOpenWeb.Services/GeoJson/GeoJsonFieldService.JobStrips.cs` | `strips.geojsonl` |
| `Shared/AgOpenWeb.Services/Coverage/CoverageTileStore.cs` | Tile file format, RLE, CRC, manifest |
| `Shared/AgOpenWeb.Services/Coverage/CoverageMapService.cs` | Cell and tile addressing (`MarkCellCovered`, `WriteTiles`, `LoadFromFile`) |
| `Shared/AgOpenWeb.Services/AgShare/` | AgOpenWeb's current AgShare client (upload, download) |
| `Plans/Completed/FILE_FORMAT_MODERNIZATION_PLAN.md`, `COVERAGE_TILED_PERSISTENCE_PLAN.md` | Design history |
