# DVD worker ownership

Menu loops and playback sessions use three shared responsibilities:

- `OwnedProcess` and the private `dvd-process-guard` contain workers, preserve
  standard streams, and perform bounded termination with process identity checks.
- `OwnedWorkspace` holds the exclusive lease, supervisor identity and durable
  deletion state. Only this object can launch a workspace worker or clean up its
  output; there is no path-only deletion API.
- One DI singleton `WorkspaceCleanupCoordinator` serves both managers. Two
  background workers handle retirement; a separate scheduler discovers abandoned
  output and retries failures every ten seconds. New retirement is queued directly
  and does not wait for a recovery scan. Repeated retirement is idempotent.

Managers decide when a menu or session has ended, remove it from their active
registry, and transfer its workspace to the coordinator. Process termination,
output drains, recovery and deletion never run under playback lifecycle locks.
Existing idle timeouts still handle clients disappearing, including Roku debugger
reloads. Host disposal allows up to fifteen seconds for queued cleanup, then
cancels outstanding waits and allows five seconds for workers to release leases.
Unfinished cleanup remains recoverable after restart. This mechanism never scans
for arbitrary FFmpeg processes.

## Platform behavior

On Windows the supervisor opens and validates its owner's process handle using
PID and creation time. It creates the worker suspended with a kill-on-close
Job Object supplied through `PROC_THREAD_ATTRIBUTE_JOB_LIST`, then resumes it.
There is no separate post-creation job assignment window. Windows executable
names and relative paths are resolved in the original caller before launching
the supervisor; changing the worker working directory or supervisor location
must not change which executable is selected. Owner exit closes the job; killing
the supervisor also closes the job. Nested workers inherit containment.

On Linux the single-threaded supervisor checks its parent process relationship
every 100 ms and reaps its worker. Owner death reparents the supervisor, so PID
reuse cannot revive the original relationship. This avoids requiring
`pidfd_open` on older kernels. Each worker gets its own process group and a
parent-death SIGKILL tied to the supervisor, rather than a transient .NET
thread. Normal worker exit and owner death terminate the group. Every playback
stage uses supervision, including nested decoder, shader, media bridge and encoder workers.
The filtered transport queues at most two raw media packets before the native
bridge combines them into one NUT stream. Each producer explicitly finishes its
track; malformed packets and interrupted producers fail the pipeline. Bridge
exit and relay failures use the same pipeline monitor and teardown as the other
workers, including cancellation and filter replacement.
The supervisor also acts as a child subreaper to reap surviving descendants
during normal cleanup. If it is itself killed, reaping adopted processes is the
responsibility of the host/container init process.

## Recovery and boundaries

Each workspace holds an exclusive `.lease-<guid>` file in its designated output
root. Keeping the lease outside the payload permits directory renames on Windows.
Windows uses exclusive read/write sharing with deletion allowed; Unix uses
`FileShare.None` for .NET's exclusive advisory lock (unlinking remains allowed).
The version 2 `.process.json` inside the workspace records the supervisor PID,
creation time and executable path. Unknown versions and legacy output are retained,
not adopted. A failed lease acquisition grants no cleanup authority.

Cleanup retains the lease while stopping the verified supervisor and draining
observers. It then atomically renames `<guid>` to `.deleting-<guid>`. Only after
that transition may recursive deletion begin. This reserved directory name is
itself a durable tombstone: partial deletion or a crash cannot erase recovery
status by removing the JSON first. Failed renames preserve the original metadata;
failed deletions retain the tombstone. Recovery reacquires the same external lease
before retrying either state. The lease is unlinked only after all payload work is
finished, while still held. Recovery also removes unused lease files left by a
crash before directory creation or after payload deletion, after locking and
rechecking both possible directory names.

Recovery only considers direct GUID or `.deleting-<guid>` children of registered
roots. Links and junctions are retained. Unknown versions, corrupt records,
identity mismatches and legacy folders without records are retained for manual
inspection. This metadata is a crash-recovery mechanism, not a security boundary
against an actor able to modify the server's private temporary files.

## Build and checks

Windows: run `scripts/Prepare-ProcessGuard.ps1 -IncludeTests` before a direct solution build or check run.
Set `STARFIN_ZIG` to a Zig executable when the local development compiler is
not present. Windows packaging invokes preparation of the production supervisor
automatically. `-IncludeTests` additionally compiles a separate, instrumented test
supervisor that pauses after creation-time containment and before worker resume.
That binary is never included in plugin packages; production has no runtime test
switch.

Linux: compile `tools/process-guard/process-guard.c` with `cc -O2` to
`tools/process-guard/linux-x64/dvd-process-guard` before a direct managed build.
The Linux packaging script does this automatically. Both packages place the
supervisor beside the native helper and include its C source. A missing
supervisor fails startup rather than launching an unowned playback worker.

`dotnet run --project tests/Starfin.Dvd.Plugin.Checks -- --ownership-only`
checks pipe/argument preservation, abrupt owner death, abrupt supervisor death,
nested workers, concurrent live-owner isolation, identity mismatch, PID reuse,
malformed/legacy records, failed ownership acquisition, failed rename and partial
deletion, metadata-free tombstone recovery, unused lease cleanup, concurrent
retirement and shutdown. Windows additionally kills the owner and supervisor
while an instrumented worker is still suspended during startup.
`scripts/linux/check-ownership.sh` runs the same scenarios inside the existing
Linux builder container with the repository mounted read-only at `/repo`.
The script replaces its entrypoint with the check host and requires PID 1,
matching the official Jellyfin container. This covers supervised worker startup
from PID 1 as well as relative executable lookup with a different worker
directory. Executables found beside the caller or relative to its current
directory are resolved before launching the supervisor, preserving that lookup
when the worker changes directories.
The native Slang transport checks exercise real filtered media, cancellation,
shader failure and process shutdown through the supervisor.

The Windows menu regression runs with
`dotnet run --project tests/Starfin.Dvd.Plugin.Checks -- --menu-loop-check <ffmpeg.exe>`.
It uses a bare executable name beside the host, generates a short menu video,
verifies HLS readiness and segment delivery, then verifies retirement cleanup.
