# weather-station


## OGD 1.0 Telemetry Schema

This game logs through `com.fieldday.opengamedata-unity` **3.0.0-rc1** using OpenGameData
**event schema v1.0**. The endpoint and schema version are inherited from the logging module and
are not set by the game.

### Elements sent on every event

| element | source | notes |
|---|---|---|
| `game_id` | module | `WEATHER_STATION` |
| `session_id`, `player_id`, `instance_id` | module | upload header |
| `timestamp` | module | local time with UTC offset |
| `game_time` | module | seconds since session start |
| `session_sequence_index` | module | monotonic per session |
| `source_version`, `game_version` | module | application version |
| `schema_version` | module | 1.0 |
| `log_version` | game | `2` |
| `condition` | module | build branch |
| `platform` | module | OS, device model, Unity version |
| `event_name` | game | the game-specific name, unchanged |
| **`event_id`** | game | **standard catalog code (see below)** |
| `event_data` | game | per-event payload, unchanged |
| **`game_state`** | game | see below |
| **`game_segment`** | game | see below |
| **`player_history`** | game | upload header, once per request |

### `event_id`

Every logging call site now passes a reserved code from the OpenGameData event catalog
(`opengamedata/ogd-standards` -> `events/0004_catalog.md`), referenced through the generated
`OGD.OGDEvents` constants rather than as a bare integer. Events previously logged by name only were
sent with the standard's `9999` ("logged without an event id"); `event_name` is unchanged, so no
existing query breaks.

#### Event code mapping (weather-station)

| event_name | event_id | catalog type |
|---|---|---|
| `session_start` | 1100 | SessionStarted |
| `device_identifier` | 1104 | SessionReset |
| `game_start` | 1000 | ApplicationLaunched |
| `headset_on` / `headset_off` | 1002 / 1003 | App Foregrounded / Backgrounded |
| `level_complete` | 3101 | EndSegmentLevel |
| `start_puzzle` / `complete_puzzle` | 3200 / 3201 | Start / EndSegmentQuestObjective |
| `epilogue_start` / `epilogue_end` | 2001 / 2002 | Enter / ExitNarration |
| `dialog_audio_start` / `dialog_audio_end` | 2110 / 2111 | Start / CompleteDialog |
| `click_argo_funfact` | 2510 | StartHint |
| `click_argo_help` | 2515 | RequestHint |
| `grab_gesture`, `grab_puzzle_object`, `grab_propeller`, | 4100 | PickUpObject |
| `grab_data_puck`, `grab_battery_component`, `grab_trash`, | 4100 | PickUpObject |
| `grab_station_handle`, `grab_solar_handle`, `grab_logger_handle`, `grab_workbench_handle` | 4100 | PickUpObject |
| `grab_release`, `release_*`, `place_*` | 4101 | PlaceObjectValid |
| `discard_object` | 4506 | DiscardResource |
| `click_cycle_temperature_component` | 4203 | ChangeObjectState |
| `battery_box_open` / `battery_box_close` / `click_rotate_drawer` | 4202 | ActivateObject |
| `click_test_uplink` / `click_test_propeller` | 4205 | UseObject |
| `location_transition` | 4402 | EnterArea |
| `gaze_object_begin` / `gaze_object_end` | 4204 | InspectObject |
| `object_highlighted` / `object_unhighlighted` | 7400 / 7401 | Reveal / ConcealInformation |

### `game_state` (per event, unchanged from the 1.0 migration)

```json
{
  "seconds_from_launch": 183.442,
  "level": 2,
  "location": "outside",
  "pos": "[1.200,0.000,3.400,]",
  "rot": "[0.000,0.707,0.000,0.707]"
}
```

### `game_segment` (per event)

```json
{ "puzzle": "battery_assembly", "phase": "ASSEMBLE" }
```

The active puzzle and the phase of work within it: `ASSEMBLE` while the player builds,
`TEST` once they start testing the result (`click_test_uplink` / `click_test_propeller`), and
`COMPLETE` on the closing event. A field whose value is unknown is **omitted** rather than sent as
`null`, so events logged outside any puzzle pay nothing for these keys.

`phase` was dropped in the enrichment round to get the session under the then-current 20%
data-growth gate. On 2026-12-16 David relaxed that gate ("add whatever fields are needed to get a
good log"), so it is restored. It carries real information: without it, telling whether a grab or a
click belongs to assembling a puzzle or to testing the build requires replaying the
`start_puzzle` / `click_test_*` / `complete_puzzle` sequence in order and carrying state forward.

**`level` is deliberately NOT restored**, even though it was dropped in the same revision.
`game_state` already writes `level` on every event (`WSAnalytics.SetGameState()`), so adding it to
`game_segment` would pay for the identical value twice — a measured **+2.75%** for nothing. That
makes it the same case as bacteria's `game_configuration` (grid dimensions: a build-time constant
identical in every row) and pennycookvr's `day` / `margo_mode` (already in `game_state`): those
were removed as **redundant**, which is good engineering, not budget-trimming, so they stay out.
`phase` was removed only to fit the budget, which is why it comes back. The standing rule holds:
never duplicate a `game_state` key into `game_segment`.

### `player_history` (upload header, once per request, NEW)

```json
{ "sessions": 2, "puzzles_done": 4 }
```

Under schema v1.0 this module sends `player_history` as a POST form field in the upload header
(`OGDLog.BuildUploadHeader`), **not** on each event, so these counters are cheap (+2.80%).

### Measured data cost

Serializer-accurate computation, **not** a runtime capture — there is no local Unity. Model built
from the pinned `OGDLog.cs` (escape → base64 → `EscapePostData`, plus the upload header).

Representative session, unchanged from the enrichment round so the numbers stay comparable:
**643 events in 161 POSTs** (batch 4).

| Stage | total | per event | vs baseline |
|---|---|---|---|
| baseline (`OGD1.0` head) | 373,487 B | 580.9 B | — |
| `{puzzle}` (as first shipped) | 427,676 B | 665.1 B | +14.51% |
| `{puzzle, phase}` (now) | 447,428 B | 695.8 B | **+19.80%** |
| `{level, puzzle, phase}` (rejected as duplicative) | 457,716 B | 711.8 B | +22.55% |

`phase` costs +5.29% on its own. `event_id` contributes **+0.00%**, because the baseline already
sent `"event_id":9999` for every event.

> **Correction to the enrichment round.** That round recorded the shipped plan as **+9.95%**. That
> figure was computed for a `game_segment` of `{level}` — the measurement script took the first key
> of the candidate `{level, puzzle, phase}` dict as its "minimal (1 field)" case — but the code
> that shipped sends `{puzzle}`, which is a longer string and costs **+14.51%**. The +22.55% and
> the 373,487 B baseline in that record both reproduce exactly; only the adopted-plan percentage
> was wrong.

