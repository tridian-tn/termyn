# Performance — measured against the §14 budget

The spec's §14 budget is the exit gate for phase P6. This records what was actually measured, on
what, and where Termyn stands against each target.

## Measurement machine

Not the reference profile. The spec defines the reference profile as **4-core / 16 GB Windows 11**;
these figures come from a **12-core (14 logical) Intel Core Ultra 7 155U / 31.5 GB / Windows 11 Pro
26200**, running the framework-dependent `ReadyToRun` publish of `Termyn.App.Windows`. It is a
developer laptop with a build toolchain and real-time antivirus active, which shows up in the tail
of the cold-start figures.

The cold-start, quick-add and scrolling figures are from the published build running over a
profile folder seeded with the **five-thousand-task reference account** described in §14, the same
one the automated budget tests (`tests/Termyn.Perf.Tests`) seed. "4 logical processors" means the
process was held to processors 0–3. On this machine that's two performance cores with two threads
each, which is less than the reference profile's four cores, not more. The memory figures are from
an earlier run against a real account holding 6 tasks.

The laptop was in use while these were taken, so whole sets of runs move by 50–100 ms from one hour
to the next. Where two builds are compared, they were started alternately, one start each in turn,
so both saw the same noise. "Reproducing these" below says how.

## Where Termyn stands

| Metric | Target | Measured | |
|---|---|---|---|
| Cold start → interactive (cache present), 5,000 tasks | p95 < 500 ms | median 493 ms, **p95 626 ms** (all cores); median 505 ms, **p95 582 ms** (4 logical) | ✗ |
| Idle private working set | < 100 MB | **17.6 MB** (82 MB total working set) | ✓ |
| Write → visible | < 16 ms | 8–13 ms at 5,000 tasks | ✓ |
| Snapshot load + first projection, 5,000 tasks | (part of cold start) | 134–142 ms | — |
| Allocated by that load + first projection | (regression gate: < 33 MB) | 30.3 MB | ✓ |
| Switching view, 5,000 tasks | one frame | 4–8 ms | ✓ |
| Search keystroke, 5,000 tasks | interactive | 0.4 ms | ✓ |
| Quick-add after hotkey | < 100 ms | median 20.5 ms, p95 26 ms | ✓ |
| Outline scroll, a line at a time (the wheel) | 60 fps (16.7 ms a frame) | median 1.8 ms, p95 3–4 ms a step | ✓ |
| Outline scroll, a page at a time (dragging the scroll bar) | 60 fps (16.7 ms a frame) | median 11.3 ms, p95 14–16 ms a step (19.5 ms in one run of nine) | ✓ |

## Cold start — closer, not there

Thirty starts of each build, alternated, over a seeded five-thousand-task profile, measured from
process creation to the end of the window's first paint, the outline's included:

| Build | Processors | Median | p90 | p95 | Slowest |
|---|---|---|---|---|---|
| `main` before #161 | all 14 | 598 | 644 | 675 | 754 |
| this | all 14 | **493** | 588 | **626** | 862 |
| `main` before #161 | 4 logical | 577 | 662 | 671 | 683 |
| this | 4 logical | **505** | 560 | **582** | 591 |

Between 70 and 105 ms comes off the median. **The gate still isn't met:** p95 is 80–130 ms over the
line whichever way the processors are set.

The clock used to stop when the window raised `Shown`, taken to mean it had painted. It hadn't:
`Shown` comes before the first paint, and the outline finished painting about 90 ms later. Figures
from before this were short by that much. `main` above was measured with its clock moved to the end
of the outline's first paint and nothing else about it changed, so the two builds are compared at the
same point.

### What changed

The start was traced stage by stage (`TERMYN_PERF_TRACE`, below), and four things came out of it.

**The cache loads on a thread of its own.** Opening SQLite, reading five thousand tasks into the
engine and parsing them for the first projection took about 116 ms, and nothing on the window's
side needs any of it until the presenter is built. It now starts as soon as the single-instance lock
is held and the log and token store exist. The settings, the framework's set-up, the hotkey and the
tray's menu (the first menu in the process, which costs about 35 ms to bring menus up at all) are
done meanwhile.

**The first sync waits for the first paint.** §14 says to sync after the first paint, and the sync
was being started from the window's load. Up to its first wait it runs on the UI thread, and
setting up the request (the proxy, the connection handler, the body) took about 25 ms before the
window was shown. It now waits until the window has painted.

**The window paints before anything else gets a turn.** What follows the first paint (the tray
icon, the quick-add box, letting the sync go) was posted from `Shown` to run after it. Windows only
paints once nothing else is waiting, though, so all of that ran first and held the paint back. The
window now paints itself in `Shown`, children and all, and the rest comes after.

**The view isn't worked out twice.** The presenter's constructor projects the model, and loading
the window then projected it again, for a window that only needed telling. That's about 14 ms at
five thousand tasks. The window now asks the presenter to raise what it already has.

### Where the time goes now

Median of the thirty starts on 4 logical processors above:

| Stage | ms |
|---|---|
| Process creation to `Main` (the runtime coming up) | 56 |
| Single-instance lock, log, token store, settings, framework set-up | 60 |
| Hotkey and the tray's menu, while the cache loads | 48 |
| Waiting for the cache to finish loading | 60 |
| Presenter construction and first projection | 51 |
| `MainForm` construction | 73 |
| Layout | 39 |
| First rows into the outline and sidebar | 27 |
| To the end of the first paint | 80 |

What's left is mostly the cache, which is still the slowest single thing and still waited on, and
building and painting the window. Closing the rest of the gap means one of: building the window's
controls while the cache loads, which needs `MainForm` to be made without its presenter; making the
cache load itself cheaper; or making the first projection's code cheaper to run for the first time.
Two things tried and dropped: switching off tiered PGO made it slower, and making the window's
controls once while waiting for the cache took longer than the wait it filled.

## Quick-add — inside the budget

Twenty-one times over the five-thousand-task profile, from the request reaching the window to the
box being painted: median **20.5 ms**, p95 26 ms, slowest 29.5 ms. The request came from a second
launch with `--quick-add`, which ends in the same call the hotkey does. The profile copy can't take
the hotkey while the everyday copy holds it, so the moment Windows takes to deliver the key isn't
counted. That's a single message and nothing like the 80 ms of headroom.

## Scrolling — inside a frame

Each step of a scroll is timed in the outline's own handling of the scroll message, which paints
what it uncovers before it returns. Ninety steps each way, a frame apart, on all processors, in a
1,900 × 900 window over the five-thousand-task profile, with the Labels column in view. The
drawing before and after the changes below was run alternately:

| Step | Before | After |
|---|---|---|
| A line, which is what the mouse wheel does (three to a notch) | median 2.0 ms, p95 3.0–3.7 ms | median 1.8 ms, p95 3.1–4.3 ms |
| A page, which redraws every row showing, as dragging the scroll bar or holding Page Down does | median 15.0–19.5 ms, p95 19.9–34 ms | median 11.3–11.4 ms, p95 14.8–19.5 ms |

Over nine runs of the new drawing, a page step's p95 was under 16.7 ms in eight, from 13.8 ms to
16.4 ms, and 19.5 ms in the other. The slowest steps, 50–60 ms, come and go with what else the
laptop is doing, as they did before.

A page's rows were most of the cost, and most of that was writing words. Timing each part of a
cell over a run of ninety pages gave about 42 µs a write, five or six writes to a row, against
10 µs for filling a cell's background and less for its dot or checkbox. Three changes, none of
which moves a pixel. Images of the outline from each build, rendered with `PrintWindow`, are
identical to the pixel, labels and the ellipses that cut them short included.

- **Words are written as a single line.** Without the flag, centring top to bottom is worked out
  by measuring the words first, and with the ellipsis that doubled each write, from about 28 µs to
  55 (a benchmark on a device context, as the list draws on). A cell never holds more than one line.
- **Nothing's written where there's nothing to write.** An undated task's due date, and a deadline
  most tasks don't have, were each a call into GDI.
- **A label's width is measured once.** It placed the label after it, and was measured afresh on
  every row; an account has a few dozen labels and thousands of rows. It's measured again when the
  font changes, as it does on a screen of another scale. The two backgrounds' brushes are kept too.

What's left of a page is about a third WinForms' and the list's own handling of the owner-drawn
rows, outside Termyn's drawing code, and the rest mostly the writes that remain.

## Memory — comfortable

Left idle with the window open, sampled from `\Process(Termyn)\Working Set - Private`:

- **Private working set: 17.6 MB** against a 100 MB budget.
- Private bytes 22.4 MB; total working set 82.3 MB, most of which is shared framework pages.

Flat across several minutes of idling — the figure at five minutes matched the one taken seconds
after the window appeared, so nothing is accumulating on the sync timer.

## What was made faster

Two changes during P6, both found by measuring rather than by reading:

**The model caches projected tasks.** Every publish read every task, and a publish happens on every
keystroke, write and sync — so five thousand tasks were re-parsed from JSON each time. Projections
are now held until their JSON changes. A snapshot went from **9 ms to 0.1 ms**, and a write reaching
the screen from **16 ms to 8 ms** — from the edge of the frame budget to comfortably inside it.

**Search rows are built on the first keystroke, not on every publish.** Search runs over the whole
account rather than the current view, which needs a second full projection. Most publishes happen
with the search box empty, and that projection is now built only when something is typed.

Later, with several tasks selected at once:

**Writes made together are one transaction.** Deleting, ticking off or moving several tasks, and
the Ctrl+Z that takes such a batch back, each committed once per task, and every commit waits on
the disk. A thousand tasks deleted together took **718 ms**, and undoing it **1,411 ms**; in one
transaction they take **28–31 ms** and **27–30 ms** (Debug, the SQLite cache, the five-thousand-task
reference account). The undo was 53–74 ms until the queue was indexed by uuid: each command taken
off it was found by reading the whole queue.

**Undoing edits drops every queued one before putting any back.** Ctrl+Z on a repeat set on all
five thousand tasks, with Todoist holding the words and the dates still queued, took **69 s**. Each
task's restore was queued before the next task's date was dropped, and dropping one read every write
queued after it. Dropped first, with the queued edits looked up once per press and the later writes
read back only as far as the one being dropped, it takes **0.3–0.6 s** (Release and Debug, in
memory).

Then the start itself (#161), described under cold start above: the cache loads on a thread of its
own, the first sync waits for the first paint, the paint goes ahead of what was posted from `Shown`,
and the view is worked out once rather than twice. That's 70–105 ms off the median at five thousand
tasks.

And the outline's drawing, described under scrolling: words written as a single line and only
where there are some, and label widths measured once. A page of rows went from a median of
15–19.5 ms to 11.3 ms.

## Reproducing these

The automated budget checks are regression gates rather than benchmarks, and run with the rest of
the suite:

```bash
dotnet test --project tests/Termyn.Perf.Tests -c Release
```

They warm each path past tiered compilation before measuring — an unwarmed measurement read three
times slower than the same code in the app, which is how the write-visible figure was first
misread as 26 ms.

The figures for the app itself come from the published build with two environment variables set.
Both are off unless set.

- **`TERMYN_PERF_TRACE=1`** writes the timings to the log directory. Each start adds a line to
  `startup.log` with its time to interactive and when each stage ended. Each quick-add box adds a
  line to `quickadd.log`. Closing the window adds a summary of the outline's scroll and paint times
  to `times.log`. It's local to the machine: a diagnostic, not telemetry.
- **`TERMYN_PROFILE=<folder>`** keeps everything Termyn stores in that folder: settings, cache,
  token, logs and downloads. It holds a single-instance lock of its own and leaves launch at login
  alone, so a copy can run beside the everyday one without touching its account.

`tools/perf` does the rest. It seeds a profile with the reference account, then starts the
published build over it. The folder has to be new or empty, or one it seeded before, which it clears
first; it won't touch a folder with anything else in it. The first sync goes through `HTTPS_PROXY` to a closed port on the
machine, so it takes the path a real one does and fails there, offline, without reaching Todoist.

```powershell
dotnet publish src/Termyn.App.Windows -c Release -o publish -p:DebugType=none
dotnet run --project tools/perf -c Release -- profile5k
pwsh tools/perf/coldstart.ps1 -Exe publish\Termyn.exe -Profile profile5k -Runs 31 -Affinity F
pwsh tools/perf/interact.ps1 -Exe publish\Termyn.exe -Profile profile5k
```

To compare two builds, give `coldstart.ps1` the other one as `-CompareExe` with a profile of its own
as `-CompareProfile`, and it alternates them.
