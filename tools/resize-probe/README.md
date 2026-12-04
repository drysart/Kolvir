# resize-probe

A diagnostic tool for the Win32 drawing tiers' resize path. It is **not shipped and not part of any
package**: it is deliberately absent from `Kolvir.slnx`, `IsPackable` is false, and nothing in the
repository references it. It exists because the fix it accompanies is justified by inspection and by
the reporter's measurement, not by one this project's build machine can take: the machine that
reported the growth is not a machine this build can reach.

It builds a **real** tier on a real window - `Win32GlSurface`, `Win32VulkanSurface` or
`Win32D3D12Surface`, whichever it is asked for - paints a full frame into it, and then resizes it the
way a drag does: a new client size every `--interval-ms` (12 by default, inside the 8-16 ms a drag
produces), oscillating within `--swing` percent of the starting size and ending exactly where it began.
Once a second it records the process's private memory, working set, handle count, managed heap, the
GC's collection counts, Skia's own resource cache and the tier's own outstanding-retained-set count.
Then it stops resizing and keeps sampling for `--settle` seconds, which is the window in which the
report's late reclaim appears.

## Do not rename the assembly

`<AssemblyName>Kolvir.Backend.Win32.Tests</AssemblyName>` is load-bearing. The backend grants
`InternalsVisibleTo` to exactly that name so its tests can drive it, and that grant is the only reason
this probe can call `Win32GlSurface.TryCreate`, `Resize` and `Present`, and read the surface's own
counters, without a seam being added to production code for a diagnostic. Renaming the assembly breaks
the build with "is inaccessible due to its protection level", and that is the failure, not a hint to
widen the surface.

## The two-run recipe

Run it on the machine that shows the problem, in **Windows PowerShell**. Nothing outside the clone is
used except the CSV files it writes.

`<pinned-commit>` is **one** commit id used by **both** runs: read it from the pull request page (top
right, beside the branch name), or from `git rev-parse HEAD` if you are already on the branch, and
paste the same value into every `<pinned-commit>` below. The recipe pins a commit instead of following
the branch tip because the two runs are a comparison, and a probe that changes between them turns it
into a comparison of two tools.

Do not quote a SHA in this file: a commit that names its own SHA stops pointing at itself the moment
the text changes, and the next person inherits a recipe that checks out the wrong tree.

```powershell
git clone https://github.com/drysart/Kolvir.git kolvir-probe
cd kolvir-probe
git fetch origin

# Control: the build that reported the growth, plus the probe, so the resize path under test is the
# unreleased one and the tool is the same in both runs.
git checkout cd22645
git checkout <pinned-commit> -- tools/resize-probe
dotnet build tools\resize-probe\ResizeProbe.csproj -c Release
.\tools\resize-probe\bin\Release\net10.0-windows\Kolvir.Backend.Win32.Tests.exe --all-tiers --width 1200 --height 800 --seconds 60 --settle 60 --csv develop-1200x800.csv

# Fixed.
git checkout <pinned-commit>
dotnet build tools\resize-probe\ResizeProbe.csproj -c Release
.\tools\resize-probe\bin\Release\net10.0-windows\Kolvir.Backend.Win32.Tests.exe --all-tiers --width 1200 --height 800 --seconds 60 --settle 60 --csv fixed-1200x800.csv
```

**Why the SHA, and why the fetch.** A branch that exists only on the remote cannot be the source of
`git checkout <ref> -- <path>` until it has been checked out once, and a clone taken before the last
push does not contain the commit at all. Both failures produce the same shape of message -
`error: pathspec 'tools/resize-probe' did not match any file(s) known to git`, or
`error: pathspec '<pinned-commit>' did not match any file(s) known to git` - which names a path or a
ref and not the real cause, so `git fetch origin` is the first line of the recipe. (`<remote>/<branch>`
also works as a ref, if your remote is not named `origin`.)

**About the control run.** `git checkout <pinned-commit> -- tools/resize-probe` copies the probe out
of that commit into the working tree on top of `cd22645`, so the checkout holds the reported build's
backend with the pinned probe, and stages the three copied files. They are not lost: the following
`git checkout <pinned-commit>` carries them because their content is identical to that commit's, and it
leaves you on a detached head at the pinned commit, which is all the probe needs.

If the pathspec error appears, the commit is not in the clone: `git fetch origin`, then check that
`<pinned-commit>` is a full commit id (`git rev-parse <pinned-commit>` should print it back). If you
would rather not think about refs at all, use two clones: `git checkout cd22645` in one and copy
`tools/resize-probe` into it, leave the other on the pinned commit.

## Window size, DPI, and what "1200x800" means

`--width` and `--height` are **physical pixels of the client area**. The probe makes itself
per-monitor DPI aware before it creates the window, so a size given here is the number of real pixels
resized; on a machine at 200 % scale, `--width 1200 --height 800` is a 1200x800 client area of actual
window, not 1200x800 of a virtual coordinate space that becomes 2400x1600.

The window is created **borderless by default**, so the client area is exactly the size asked for and
`SetWindowPos` can keep it there as the probe resizes - a framed window's insets would make the resize
request and the client area differ, and then two runs would not be the same surface. `--bordered`
creates a framed window anyway; the first lines always print both numbers:

```
probe: window client 1200x800 physical | dpi 192 (scale 2.00) | dpi aware True
probe: tier gl | renderer NVIDIA Corporation / NVIDIA GeForce RTX 5090/PCIe/SSE2 | retained True
```

If the process could not be made DPI aware (anything older than Windows 10 1703) the probe says
`dpi aware False` and warns that the sizes are virtualised - in that case the same arguments on two
machines at different scales are **not** the same surface.

## What the CSV means

One row per second, tagged with the phase it was taken in:

```
second,phase,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc0,gc1,gc2,skia_cache_bytes,skia_cache_resources,retained_outstanding,trim_ms,presents_per_second,resizes_per_second,video_used_bytes,video_budget_bytes,retained_surface
```

`phase` is `idle` (the one sample before resizing starts), `resizing` (the drag) or `settle` (after it
stopped). `skia_cache_bytes` is Skia's own resource cache for that tier's context: **the figure that
says whether a rebuild's memory was given back or merely moved into the cache**.
`retained_outstanding` and `trim_ms` are the GL and Vulkan tiers' own counters - how many per-size sets
of GPU objects are still waiting for a purge, and how long the last purge took. The Direct3D 12 tier
releases in its own reallocation and reports 0 for both, which is why the report says so on its line
rather than reading as "no accumulation".

On the **control** tree those two columns are 0 for every tier as well, because that build has no
counter to read - the probe reads it by name and answers 0 when it is not there, which is what lets the
same file compile against both builds. The comparison between the two runs is `private_bytes` and
`skia_cache_bytes`; `retained_outstanding` is the fixed build's proof that a purge ran per resize, not
something the control can report.

Three figures decide it:

* `private_bytes` - what Task Manager shows as the process's memory. This is the figure the report's
  table is in.
* `skia_cache_bytes` - the cache, which is what a purge is supposed to bound.
* `handles` - kernel handles the process owns.

`video_used_bytes` is this process's usage of the adapter's local memory (`IDXGIAdapter3::QueryVideoMemoryInfo`),
which the Direct3D 12 tier can answer and the other two cannot; a machine with no `IDXGIAdapter3`
prints 0 and the report line says the figure was not reported rather than implying it was.

`retained_surface` is 1 while the tier is painting into its retained buffer. A 0 means it fell back to
painting straight into the framebuffer after a failed present - a different kind of frame, and on the GL
tier that is what a present path dying looks like. The summary names the seconds it happened at.

`presents_per_second` and `resizes_per_second` are what the probe actually achieved, not what it asked
for. A tier that cannot keep up with `--interval-ms` does fewer: at 12 ms the request is ~83/s, and a
tier that reports 53/s is 16 ms per resize because the resize itself costs that long. That matters
because the purge happens once per resize, so the purge rate is the resize rate and not the request
rate.

## The decay, and what its shape identifies

The probe prints one line describing what happened after resizing stopped, and the shape is the most
informative single observation in the run:

| Shape | What it is |
|---|---|
| `DECAY immediate` - most of it back in the first second | a collection or a trim that ran because the work ended, i.e. something that was waiting for the resize storm to stop |
| `DECAY step at t=N s` - one second returns most of it, later | something periodic: a timer, a pool that is trimmed on an interval |
| `DECAY gradual` - no single second returns more than half | a reclaimer working as memory is asked for - the driver returning pages as the memory manager asks, not an event |
| `DECAY none` | nothing came back in the window: memory held, not memory queued |

The report's ~30 second reclaim is a **gradual** or a **step at t≈30 s** shape depending on which
mechanism it is; the line says which, and the CSV holds every sample so the line can be argued with.
Believe the columns over the shape line if they disagree.

`--gc` collects at the end and prints the process after it, which separates collectable managed
garbage from memory that is genuinely held: on this class of defect the residual is not managed, and a
collection leaving it in place is what says so.

## Two instruments for a stale edge: `--trace-sizes` and `--edge-scan`

A band of the wrong colour along the right and bottom edge during a resize has two possible causes, and
telling them apart decides who owns the bug. Both instruments are opt-in and both print a verdict.

**`--trace-sizes PATH`** writes one row per present with what the probe asked for, the window's client
area, the tier's own extent, the retained surface it paints into, and (where the tier can be asked) the
swap chain's own buffers, then counts the frames where they disagreed - a one-pixel difference counts.
If they agree at every present, the tier is drawing the whole of a target that is the size of the
client, and the band is not a size the tier got wrong:

```
probe: geometry agreed at all 800 presents - the client area, the tier's extent, the retained surface and the chain's buffers were the same size every frame
```

**`--edge-scan`** reads the window's own pixels back after each present (one `BitBlt` of the client
rectangle into a bitmap allocated once, then six `GetPixel`s) and asks whether the frame's own
background colour reaches the right and bottom edge. A pixel in the middle of the window is read as a
control: if it is not the colour the probe painted, the window was not captured - occluded, or a session
with no composed desktop - and that frame is counted as unverified rather than as clean. What it found
on this VM, on the Direct3D 12 tier at 1200x800:

```
probe: the edge scan found an uncovered band on 0 shrinking, 440 growing and 1 settled frames of 962 captured (widest 16px): frame 2 grow 1215x810: an edge at 6px is #D4D0C8, not the frame's colour | ...
```

`#D4D0C8` is the window class's background brush, which is what is under the frame - so the band is
**uncovered window, not stale content**. A later run of the same loop found no bands at all (0 of 801),
which is the point: the band is a race, not a state. A flip-model chain is presented one-to-one
(`DXGI_SCALING_NONE`, `Win32D3D12Interop.cs`), so while the compositor is still showing the frame from
before a size change, the newly exposed area has nothing in it and is drawn in the window's background.
Whether a capture lands on the near side of that composition or the far side is scheduling, which is why
the count varies between runs and why the artifact is a flicker that goes away when the drag stops.

Two things follow, and both are worth checking before blaming a tier: the band appears where the window
is momentarily **larger** than the last composed frame, and it cannot appear on a tier with no chain to
be behind - which is why the GL tier, drawing into the window's own framebuffer, does not show it.

## One tier per process

A GL run's driver pool would otherwise be counted in the Vulkan run's figures, so `--all-tiers`
re-launches this executable once per tier, each in its own process, and treats "this machine cannot
build that tier" as an answer rather than a failure. A single `--tier gl` run is what to do when only
one tier is under discussion.

`--tier auto` (the default) tries GL, then Vulkan, then Direct3D 12, and reports what came up. The
reporter's defect is the first two; Direct3D 12 is the control, because its reallocation already
purges Skia's cache and it is the tier that does not show the growth.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | the run completed |
| 1 | `--all-tiers` could not start a child process |
| 2 | the window could not be created |
| 4 | the tier was lost during the run (a resize or present failed); the samples taken are still reported |
| 5 | the tier refused to be built on this machine - the reason is printed, and with `--all-tiers` this is not a failure |
| 6 | **the window stopped tracking the requested size** (`SetWindowPos` failed, or `GetClientRect` disagreed more than three times). The run is refused rather than reported, because every column would be about a surface nobody asked for |

## The window has to be composed, and it has to be the size it says

Two separate things can go wrong with the window, and both were, in the first version of this probe:

* **The queue has to be pumped.** A thread that resizes every 12 ms and never calls
  `PeekMessage`/`DispatchMessage` is a thread Windows decides is not responding. Measured on Windows 11
  with this loop: `IsHungAppWindow` flips to true **five seconds** into the run and stays there, while
  the client rectangle keeps tracking perfectly. A window in that state is not composed - the
  compositor keeps the last frame it had - so it looks frozen and gains black regions where it grew,
  even though the tier is resizing to the size asked for. The probe pumps after every size change and
  every present, and asks `IsHungAppWindow` each iteration; if a machine reports it anyway, the run says
  so and says that it is then a memory measurement and not an observation of what a window shows.
* **The size asked for has to be the size the window has.** After every `SetWindowPos` the probe calls
  `GetClientRect` and compares. Any miss is counted and named; more than three ends the run with exit
  6. This one did *not* catch the freeze above - the rectangle was right while the picture was not -
  which is why both checks exist. It catches the other class: a shell or a minimum-size constraint
  clamping the window so the tier presents a surface bigger or smaller than the client area.

The console says which happened, so a run is never silently about something else:

```
probe: the window tracked every one of the 1952 requested client sizes
probe: the window stayed responsive for the whole run, so it was composed throughout
```

## Flags

| Flag | Meaning |
|---|---|
| `--tier NAME` | `gl`, `vulkan`, `d3d12` or `auto` (default `auto`: the first that builds) |
| `--all-tiers` | re-launch once per tier, each in its own process |
| `--width N` / `--height N` | client size in **physical pixels** (default 1200x800); see the DPI section |
| `--seconds N` | how long to keep resizing (default 60) |
| `--settle N` | how long to keep sampling after resizing stops (default 60) |
| `--interval-ms N` | pause between size changes (default 12, the 8-16 ms a drag produces) |
| `--swing PCT` | how far the size oscillates either side of the start (default 5) |
| `--oscillations N` | how many full swings across the resizing phase (default 40); a whole number, so the window ends at the size it began at |
| `--bordered` | create a framed window instead of a borderless one; the frame's insets make the client area differ from the request |
| `--gc` | collect at the end and report what is left |
| `--csv PATH` | also write the samples to PATH (with `--all-tiers`: one file per tier) |
| `--trace-sizes PATH` | one row per present with the requested size, the client area, the tier's extent, the retained surface and the chain's buffers, plus a count of the frames where they disagreed |
| `--edge-scan` | read the window's pixels back after each present and count the frames whose right or bottom edge did not reach the frame's own colour |

## What it does not do

* It calls the tier's `Resize` and `Present` directly, which is the pair the window makes from
  `WM_SIZE` and `WM_PAINT`; it does not send `WM_SIZE`, so a real drag's modal size loop
  (`WM_ENTERSIZEMOVE`) is not exercised. The allocation path measured is the same one. The window
  itself is resized and its queue pumped, so the sizes and the composition are real.
* It does not paint the application's control tree. It paints a full frame - a background, a strip and
  text, so the glyph atlas is in play - which is enough for the surface, the targets and the cache, and
  is not the demo's per-control cost.
* It reports process memory, the cache and the driver's own figure where the tier can ask. It cannot
  see the driver's internal pool, so "the driver is holding it" is a conclusion drawn from the shape,
  not something this tool reads.
* It is not a visual test. It can tell you the window had the right rectangle and was composed; it
  cannot tell you what was on the screen.
