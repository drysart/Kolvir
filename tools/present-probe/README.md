# present-probe

A diagnostic tool for the Direct3D 12 present path. It is **not shipped and not part of any
package**: it is deliberately absent from `Kolvir.slnx`, `IsPackable` is false, and nothing in the
repository references it. It exists because the fix it accompanies is justified by a measurement, and
the machine that reported the defect is not a machine this project's build can reach.

It builds the real `Win32D3D12Surface` -- window, device, flip swap chain and retained surface -- and
presents a moving strip into it as fast as the tier allows, which is the shape a scrollbar drag
produces. Once a second it records the process's private memory, working set, handle count, managed
heap and the adapter's memory usage, then fits a slope over the run.

## Do not rename the assembly

`<AssemblyName>Kolvir.Backend.Win32.Tests</AssemblyName>` is load-bearing. The backend grants
`InternalsVisibleTo` to exactly that name so its tests can drive it, and that grant is the only reason
this probe can call `Win32D3D12Surface.TryCreate` and `Present` without a seam being added to
production code for a diagnostic. Renaming the assembly breaks the build with "is inaccessible due to
its protection level", and that is the failure, not a hint to widen the surface.

## The two-run recipe

Run it on the machine that shows the problem, in **Windows PowerShell**. Nothing outside the clone is
used except the CSV files it writes.

`<pinned-commit>` is **one** commit id used by **both** runs: read it from the pull request page (top
right, beside the branch name), or from `git rev-parse HEAD` if you are already on the branch, and
paste the same value into every `<pinned-commit>` below.

The recipe pins a commit instead of following the branch tip on purpose. The two runs are a
comparison, and a probe that changes between them turns it into a comparison of two tools: the window
sizing, the reported figures and the verdict have all changed between versions of this file. Pin once,
use it for both halves, and write down which commit it was.

Do not quote a SHA in this file: a commit that names its own SHA stops pointing at itself the moment
the text changes, and the next person inherits a recipe that checks out the wrong tree.

```powershell
git clone https://github.com/drysart/Kolvir.git kolvir-probe
cd kolvir-probe
git fetch origin

# Control: develop plus the probe, so the unfixed present path is what runs.
git checkout 06b3edb
git checkout <pinned-commit> -- tools/present-probe
dotnet build tools\present-probe\PresentProbe.csproj -c Release
.\tools\present-probe\bin\Release\net10.0-windows\Kolvir.Backend.Win32.Tests.exe --width 3840 --height 2160 --borderless --seconds 180 --interval-ms 0 --cool-off 30 --gc --max-private-mb 8192 --csv develop-3840x2160.csv

# Fixed.
git checkout <pinned-commit>
dotnet build tools\present-probe\PresentProbe.csproj -c Release
.\tools\present-probe\bin\Release\net10.0-windows\Kolvir.Backend.Win32.Tests.exe --width 3840 --height 2160 --borderless --seconds 180 --interval-ms 0 --cool-off 30 --gc --max-private-mb 8192 --csv fixed-3840x2160.csv
```

**Why the SHA, and why the fetch.** A branch that exists only on the remote cannot be the source of
`git checkout <ref> -- <path>` until it has been checked out once, and a clone taken before the last
push does not contain the commit at all. Both failures produce the same shape of message --
`error: pathspec 'tools/present-probe' did not match any file(s) known to git`, or
`error: pathspec '<pinned-commit>' did not match any file(s) known to git` -- which names a path or a
ref and not the real cause, so `git fetch origin` is the first line of the recipe. (`<remote>/<branch>`
also works as a ref, if your remote is not named `origin`.)

**About the control run.** `git checkout <pinned-commit> -- tools/present-probe` copies the probe out
of that commit into the working tree on top of `06b3edb`, so the checkout holds develop's backend with
the pinned probe, and stages the three copied files. They are not "lost": the following
`git checkout <pinned-commit>` carries them because their content is identical to that commit's, and it
leaves you on a detached head at the pinned commit, which is all the probe needs.

If the pathspec error appears, the commit is not in the clone: `git fetch origin`, then check that
`<pinned-commit>` is a full commit id (`git rev-parse <pinned-commit>` should print it back). If you
would rather not think about refs at all, run the two compositions in two clones: `git clone` twice,
`git checkout 06b3edb` in one and copy `tools/present-probe` into it, leave the other on the pinned
commit.

The probe prints the tier and the adapter it got, and exits with code 3 (naming the failing step) if
the D3D12 tier cannot be built at all. It exits with code 4 if it stopped itself at
`--max-private-mb`.

## Window size, DPI, and what "3840x2160" means

`--width` and `--height` are **physical pixels**. The probe makes itself per-monitor DPI aware before
it creates the window, so a size given here is the number of real pixels presented; on a machine at
150 % scale, `--width 3840 --height 2160` is 3840x2160 of actual window, not 3840x2160 of a virtual
coordinate space that becomes 5760x3240.

Do not assume it -- read the first two lines, which always print both numbers:

```
probe: window client 3840x2160 physical | dpi 192 (scale 2.00) | dpi aware True
probe: tier d3d12 | renderer ... | chain 3840x2160 scaling 1 | retained True
```

The chain is built to the **client area that was actually created**, not to the requested number, so a
window the shell clamped to the monitor (or one created without `--borderless` on a display exactly as
large as the request) reports the smaller size and says so:

```
probe: NOTE asked for 3840x2160 but the window's client area is 3827x2135; the chain and the retained
surface are built to the client area
```

Two things follow. `--borderless` is how a size equal to the whole display is really reached, because
a bordered window that exactly fills the screen loses its edges to the frame. And if the process could
not be made DPI aware (anything older than Windows 10 1703), the probe says `dpi aware False` and
warns that the sizes are virtualised -- in that case the same arguments on two machines at different
scales are **not** the same surface, and the sizes in the two CSVs will differ.

This is not pedantry. A run labelled 4K whose size was virtualised measured a window spanning two 4K
monitors, which is why its growth rate looked worse than a desk-sized window would; the mechanism is
the same, but the area, the present cost and the slope all scale with it.

## What the CSV means

One row per second:

```
seconds,private_bytes,working_set_bytes,handles,gc_heap_bytes,gc2,video_used_bytes,video_budget_bytes,presents_per_second,draw_ms,present_ms,retained_surface
```

Three figures decide it, and **only one of them has to move**:

* `private_bytes` -- the number Task Manager shows as the process's memory.
* `handles` -- kernel handles the process owns.
* `video_used_bytes` -- this process's usage of the adapter's local memory (`IDXGIAdapter3`).

The defect shows up in different columns on different hardware, which is why the verdict takes any of
them. On a software adapter (WARP) the unfixed path grew **~1.1 handles and ~176 KB of private memory
per present**. On the machine that reported the bug -- an RTX 5090 whose window was larger than 4K --
the same run grew **292 MB -> 4.93 GB of private memory in 82 s (about 56 MB/s) while handles went
498 -> 506**, and then the process died with an access violation inside Skia's
`gr_direct_context_flush_and_submit`. A run like that is a slope even though handles barely moved.

So a **straight line in any of the three at a steady `presents_per_second`** is the accumulation; the
slope divided by the presents is the cost per frame. A flat line in all three, at a present rate the
card sustains, refutes it.

**Believe the columns over the verdict line.** The verdict is a convenience computed from thresholds
that are printed just above it; if an older probe's verdict disagrees with three steadily climbing
columns, the columns are the measurement.

Both a whole-window and a steady-state figure are printed, and the verdict uses the steady state (the
last 60 % of the presenting samples). A run that saturates and then settles has a warm-up ramp and a
flat tail, and a single least-squares line through both reports the ramp as if it were the rate: one
recorded fixed run went from 216 MB to 241 MB during its first minute and then moved by -111 KB over
the next hundred seconds, which a whole-window fit prints as ~200 MiB/min. When that happens the probe
says so on its own line.

`--cool-off 30` keeps sampling for 30 s after the last present, which separates a queue that drains
from memory that is never released; `--gc` collects once at the end and prints the process afterwards,
which separates collectable garbage from what is genuinely held.

`draw_ms` is the probe's own paint of the moving strip; `present_ms` is the whole `Present()` call,
GPU wait included. `presents_per_second` is what the repaint rate actually reached, and the pair
`presents_per_second` x `present_ms` is the fraction of the second the present path consumed: at 265
presents/s and 3.65 ms the card is about 97 % saturated on a 240 Hz panel, and the queue is growing.

### The cap

`--max-private-mb` (default 8192) is a safety line, not a measurement: an unfixed control run reached
4.6 GiB and then crashed inside Skia, which is the machine going down rather than a result. When the
cap is passed the probe stops presenting, cools off if a cool-off was asked for, flushes the CSV,
prints the verdict from the samples already taken and **exits 4**. The control run therefore ends as a
measurement even on hardware where it would otherwise take the process with it.

## Flags

| Flag | Meaning |
|---|---|
| `--width N` / `--height N` | window size in **physical pixels** (default 1024x768); see the DPI section |
| `--borderless` | create the window with no frame, which is how a size equal to the whole display is reached |
| `--seconds N` | how long the presenting phase runs (default 180) |
| `--interval-ms N` | pause between presents; 0 (default) presents as fast as the tier allows |
| `--cool-off N` | stop presenting after the run and keep sampling for N seconds |
| `--idle` | present once, then only sample: the control for "does it grow with no repaints" |
| `--gc` | collect at the end and report the process after it |
| `--max-private-mb N` | stop presenting once the process holds N MiB (default 8192; 0 disables). Exits 4 after reporting, so a runaway control run does not take the machine with it |
| `--csv PATH` | also write the samples to PATH |
