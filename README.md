# AI Fleet Cluster Performance Viewer

A Windows desktop viewer for finding the processes behind CPU and disk activity across the Windows host, Hyper-V guests, and WSL.

### Read live samples without opening the desktop

Run the installed executable with `--collect` and redirect standard output to a file or pipe. Each UTF-8 JSON line contains a host CPU process sample and a physical disk path sample from the same collectors used by the desktop. The default interval is ten seconds. Use `--interval 5 --count 3 --disk 0` for three five-second CPU samples with Disk 0 path detail. Omitting `--disk` includes every observed device layer, including potentially overlapping Storage Spaces layers. Windows tracing permissions still apply. The disk status field carries any trace error.

Frames carry the host, boot time when available, capture identity, sequence, separate measurement windows and path coverage. Disk paths use a rolling window and a blank path retains unmatched reads, writes and operation counts. Replace the previous disk frame when refreshing a ranking. Add `--guests` to include running Hyper-V and WSL CPU samples and guest files behind active VHDX paths. Each client can independently expand a guest for both resources. CPU shares apply to the measured host budget. Missing samples retain the host rows. Disk totals conserve each direction and operation count, including backing-file traffic without a guest weight. Windows samples continue while guest discovery or tracing is pending.

### Export file windows to history

The Windows executable accepts `--export [windows.ndjson]`. The portable .NET entry point is `Export/PerformanceViewer.Export.csproj`. Both read collector windows from the supplied file or standard input and send host physical file intervals to an OTLP/HTTP logs receiver. Set `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT` to its full logs URL. Optional request headers use `OTEL_EXPORTER_OTLP_LOGS_HEADERS` or the shared `OTEL_EXPORTER_OTLP_HEADERS` setting.

The exporter preserves each window identity and includes unresolved files in the read/write byte and operation totals. It checks coverage before sending, compresses requests and retries transient failures. A failed input line is reported on standard error and the command exits unsuccessfully. Replaying the original file sends the same identities. The local viewer runs independently of export.

To archive a running Windows source, add `--archive DIRECTORY` to its `--collect` arguments and set the same OTLP logs endpoint in the collector environment. A browser or desktop client can continue reading the same live stream. Each completed window is written to the local directory before publication. A background sender moves acknowledged compressed OTLP requests from `pending` to `delivered/yyyyMMdd`. Restarting collection with the same directory resumes pending deliveries, preserving their original capture IDs and counts. Use one directory per collector and provision storage for the retained files. A finite `--count` run waits for delivery and reports a failed delivery through its exit status.

During ETW startup the live stream can contain CPU samples and a disk status before the first measured disk interval. Archiving starts with the first measured interval, including an idle interval with zero operations.

### Local web viewer

The browser and the native window render the same Razor resource cards. CPU and Disk share the scope, wrapping layout, filter, chart and detail controls. Select a card to reveal its toolbar. Use Graph, Metrics or Details to change what the card displays. Use Scope to make the card the overview and the breadcrumb to return to a parent scope. Click empty space or select the same card again to clear the selection. Close the overview details with ×, reopen them with the list icon, or drag their upper divider to resize.

Turn CPU and Disk on independently to compare both in the same window. They share the collector and search field, and each keeps its own scope, details and sort. The viewer remembers visibility, Disk grouping and ranking settings in the current browser or desktop profile. Each new session starts at system scope.

Enable **View settings → CPU cards → Logical processors** to show per-processor CPU cards. This preference starts off and is saved across restarts. The Processes table ranks activity across the selected host or guest because the process samples aggregate CPU time across processors.

CPU and Disk details start with Process, PID, Environment, host impact, and guest usage. Click a numeric header to rank by that measurement. Each resource remembers its own sort. Disk Paths adds File and Folder. Throughput and operation counts follow the selected disk scope, including guest reads and writes when scoped to a guest device.

CPU guest cards show the entire VM's measured share of host capacity. Where the VM has a matching Windows `vmmem` process, the card also shows its separately measured CPU time for comparison. Process rows use the guest samples to attribute that VM total, and the CPU details report how much remained unattributed. WSL has one shared measured VM total, with attributed CPU shown separately for sampled distributions.

Open **View settings** beside the CPU and Disk buttons. **Disk cards** groups the hierarchy preview and activity cutoffs. The same panel contains display limits, host and guest selection, and history. The toolbar shows the collection status.

- **Group by → Volumes and mounts** shows host volumes. **Inside volumes** lets you independently show **Busy folders** and **VM and WSL disks**. The guest branch nests the guest owner, then each VHDX and its guest devices.
- **Group by → Windows and guests** shows separate cards for Windows file I/O, unattributed I/O, and each VM or WSL distribution. A guest's VHDX files stay together across host volumes. A VHDX with no known owner stays available as a standalone card.
- **Card focus → Virtual disk files only** shows the backing files and their guest devices directly within the current scope. Overview totals and details retain that scope. Switch back to **Use disk grouping** to restore the hierarchy and branches.

All groupings use the same system totals. A VHDX's Processes and Paths include guest activity tied to that backing file. They report guest logical I/O separately from measured Windows read and write rates.

The Disk overview breaks captured host reads and writes into Windows files, VM/WSL disk files, and unattributed I/O. Its totals cover the file trace window. The timeline reports the device-counter rates and peak active time. At system and host scope, the overview shows how many measured disk instances it includes and the rate reported separately by any excluded instances. Those rates can overlap where a volume and its backing drives both report the same I/O.

In **View settings → Display → Sample values**, choose **Average**, **Peak**, or **Both** (the default).
The setting applies to CPU and Disk summaries, cards, processes and paths. The Windows collector takes two observations
per refresh at the default sampling rate. Averages use the duration of the latest measurement window, and peaks use the
highest observation within that window. Trace intervals use the completion timestamps after the trace has had time to
deliver buffered events. The chart keeps earlier averages as history. Device total uses read plus write
from the same observation. Operation totals count the full window and peak operation counts describe a single observation.
Older recordings with interval totals can display their averages. A dash in a peak column indicates missing observations.

Disk details expand Windows kernel I/O into guest processes when their samples identify the activity. Remaining kernel requests appear under the measured virtual disk, Windows file, filesystem metadata, or paging workload. Requests without a path are shown as unattributed Windows disk I/O. A backing file shared by multiple guest devices keeps its host bytes on the backing file. The guest device rows still show their own measured file activity.

In **View settings**, **Disk details** → **Break down Windows System I/O** is on by default. Turn it off
to retain the Windows System (PID 4) name for host requests that remain after guest expansion.
**Show activity inside guests** controls the separate expansion into guest processes and paths.
Unidentified files on unmounted devices keep their disk number in the details. They still contribute to the
unattributed path total. With **Include all disks**, device I/O and the volumes it backs can both be counted.

### Live Windows disk acceptance

With Source mode already collecting on the local Windows host, run this check from an elevated shell.
Use the local Source server origin if its address differs.

```powershell
dotnet build Checks/PerformanceViewer.Checks.csproj -c Release
dotnet Checks/bin/Release/net10.0/PerformanceViewer.Checks.dll --disk-conformance http://127.0.0.1:5217
```

The browser controls check is `dotnet run --project Checks -c Release -- --web-controls http://127.0.0.1:5217 <screenshots-directory>`. It covers narrow split panes, capture visibility, card sorting and metric overrides, persisted column sizing, and visible-only validation panes. Set `VIEWER_TEST_BROWSER_EXECUTABLE` for an explicit browser path, or `VIEWER_TEST_BROWSER_CHANNEL` for an installed channel.

The other live checks are modes of the same program: `--shared-collector <published PerformanceViewer.Web executable>` (one loopback
port admits one collector; CI runs it), `--preopen <stable collector> <candidate collector>` (manifest disk fallback on Windows with files
opened before capture), `--orbstack-viewer <published Web folder> <MacCollector.dll> <OrbStack machine>` and `--mac-live <checkout>`
(macOS, see MacCollector/README.md). The browser checks use Playwright's Chromium, or the channel VIEWER_TEST_BROWSER_CHANNEL names.

### Metric provider validation

Toggle **Validation** alongside CPU or Disk. Each provider toggle opens a comparison pane and starts its check. The viewer remembers the selected panes. Closing a pane or turning off Validation cancels its checks. CPU timing typically finishes within 45 seconds of a first sample. The interactive disk check uses one short matched window and allows up to 55 seconds. Successful disk reports refresh at most once every 15 minutes while the pane is open. The command-line disk conformance check still collects three one-minute windows. A trace loss reported by either source applies to the current check.

On Windows, the Source and Package shells each remember their last window position, size, and maximized state.

The Windows collector reads cumulative process times throughout each window and retains exit times for processes it sees. A process that starts and exits between successive reads can escape observation. CPU details show each measured PID and its observed Windows parent name and PID when available. The filter also matches the parent, so a search for `conflux` can surface work in its Node, Codex or PowerShell children. Windows parent IDs are checked against process creation times before attribution.

Open the **Process trees** CPU card to see the busiest Windows process trees. Double-click a card or choose **Scope to this** to see its child cards and PID-level details. A card's CPU includes its descendants, in percent of host capacity. The CPU pane owns this scope. Disk attribution uses separate I/O records.

```powershell
dotnet run --project Checks -c Release -- --validate http://127.0.0.1:5217 windows-process-timing task-manager-details
```

The check exits unsuccessfully if a selected provider has no observations, has incompatible observations, or finds missing or mismatched viewer data. Resource Monitor Disk uses the original independent manifest decode and 5% directional check. Windows process timing measures per-PID CPU at a shorter cadence and checks executable totals against the viewer. It reports material omitted PIDs even when the top-level CPU appears plausible.

Task Manager Processes and Details, and Resource Monitor CPU and Average CPU, read open native views through Windows accessibility when those views expose a CPU grid. These readings carry a capture timestamp. A displayed number without an authoritative interval and measurement basis is shown as **Incomparable**. The provider also reads timestamped evidence from `Validation:CaptureDirectory` (the viewer's local app-data Validation directory by default), using the provider ID as the JSON filename. A record uses the following shape.

```json
{
  "provider": "task-manager-details",
  "host": "PC-LEGION",
  "start": "2026-11-29T19:49:04.732Z",
  "end": "2026-11-29T19:49:09.785Z",
  "rows": [{"label":"conflux.exe","basis":"ProcessTime","cpuPercent":10,"pid":42}]
}
```

Use `Display` or `ProcessorUtility` for display values whose meaning differs from per-PID processor time. `GroupedDisplay` requires a corresponding group in the viewer. A verified measurement interval is required for an acceptance verdict. The screen capture result always identifies when an interval is unavailable.

ClickStack is optional. Put `Validation:ClickStack` under the viewer’s per-user `%LOCALAPPDATA%/AIFleetPerformanceViewerShell/Validation/appsettings.json`, or use launch configuration. Configure entries with an authenticated ClickHouse read endpoint, an exact AI Fleet environment, and `Mode` of `host` or `processes`. Built-in IDs are `clickstack-host` and `clickstack-processes`. Additional IDs can use `Executables` to limit a process rollup. For example, a PC Legion Conflux provider can use:

```json
{
  "Id": "clickstack-legion-conflux",
  "Name": "ClickStack - PC Legion Conflux",
  "Mode": "processes",
  "Environment": "pc-legion/windows",
  "Executables": ["conflux.exe"],
  "Endpoint": "https://clickhouse.example/",
  "User": "viewer",
  "PasswordEnvironment": "VIEWER_CLICKHOUSE_PASSWORD"
}
```

The host series reads `system.cpu.utilization` and removes idle time. A process series sums `process.cpu.utilization` by PID and process birth, keeping the selected executable population. `LookbackMinutes` defaults to 60 and bounds the search for the latest two captures. The checks keep both rollups distinct and require compatible timestamps before comparing them.

The disk conformance provider independently decodes the Windows Kernel-Disk manifest that Resource Monitor uses. It compares all-disk totals over three matched intervals of at least 60 seconds.
It permits a 5% difference in combined bytes and reports the read and write differences separately. The
reference bounds account for the 100 ms buckets at the start and end of each interval. It also requires exact
read bytes, write bytes, reads and writes across the host and per-disk data, the attributed rows, and the
PID 4 split. Each window produces a JSON result. Device counter rates and PID 4 completion totals are
reported alongside the reference. The check compares the collector's one-second file activity to the independent
manifest trace using Resource Monitor's **Disk Activity** definition. It uses the exact UTC second and only completions with a file object,
then checks that the sum of the absolute byte differences across the sampled seconds stays within 5% of the
reference bytes. The independent trace supplies the reference even when the Resource Monitor window is stale.

Card colors use the same scale at every nesting level. CPU colors show the share of total host CPU capacity, including for individual logical processors. Disk colors show the share of captured host read and write bytes in the current disk coverage. Grouping, search, and drilling into a card keep that host reference. A guest device shows its own file rates, including cached I/O, and takes its color from the host traffic of its mapped backing file. Devices with a shared backing file stay neutral when their individual host shares are unavailable.

The Disk source selector can also read archived physical or guest-logical intervals from a ClickHouse HTTP endpoint. Configure a `FileHistory` array on the web server. For example, one entry can be `{"Name":"Workstation history","Endpoint":"http://127.0.0.1:8123/","Host":"WORKSTATION","Scope":"host","Layer":"physical","LookbackHours":24}`. For authenticated endpoints set `User` and `PasswordEnvironment` on the entry. The latter names an environment variable on the server. Use HTTPS for credentials sent to a remote endpoint.

Choose a source on Disk and enter the UTC end time. The app reads the latest measured window ending at or before it within the lookback. Its rates use that sample’s own duration. The browser and native window use the same rankings, including unresolved operations. Selecting Live returns to the running collectors. This source expects the `otel.performance_file_window_latest` view over exported file windows.

The browser and MAUI shell can show CPU and disk timelines from a Prometheus-compatible HTTP API. Set `MetricHistory` on the web server with the server base `Endpoint`, a `CpuRatio` range expression returning busy fractions, and `DiskReadBytesPerSecond` and `DiskWriteBytesPerSecond` expressions returning byte rates. Each result label set has its own series. Process and file rows continue to use their own measured windows.

For example, Fleet's existing recording rules are `fleet:host_cpu_busy:ratio`, `fleet:host_disk_read:bytes_per_second` and `fleet:host_disk_write:bytes_per_second`. Standalone installations can supply their own expressions. The defaults are `RangeSeconds=600` and `StepSeconds=10`. VictoriaMetrics supports an optional `LatencyOffsetSeconds`; omit it for Prometheus. `BearerTokenEnvironment` optionally names a server-side credential. Queries are shared per resource and step across connected clients.

Run `dotnet run --project Web/PerformanceViewer.Web.csproj` with .NET 10 and open `http://127.0.0.1:5217`. The Blazor server owns one reader per configured source across browser tabs. The CPU and Disk lists rank both Windows hosts together. Disk ranks processes and file paths with separate read, write and total rates, and can show busy folders as cards. Source status identifies old samples and offline collectors. A replay remains selectable after the last frame.

In `Web/appsettings.json`, configure a local command, SSH command or replay file for each source. For example:

```json
{
  "Sources": [
    { "Name": "Local", "Command": "aifleet-performance-viewer.exe", "Arguments": ["--collect", "--guests", "--disk", "0"] },
    { "Name": "Remote", "Command": "ssh", "Arguments": ["-o", "BatchMode=yes", "windows-host", "aifleet-performance-viewer --collect --guests --disk 0"] },
    { "Name": "Recorded", "ReplayFile": "/path/to/windows.ndjson" }
  ]
}
```

The local command can be an absolute path to the published executable. The remote command runs in the configured SSH account and needs the same tracing permissions as a local viewer. If two healthy sources report the same host, their configuration order selects the active one. Stale live sources drop out of the ranking after `StaleAfterSeconds` (default 30).

### Optional native desktop window

`Native/PerformanceViewer.Native.csproj` opens the local Razor UI in a .NET MAUI WebView. The web host owns sampling. Package mode runs the web host and collector from the installed release. Source mode watches the checkout and builds the web host and collector into the viewer's local app-data runtime directory on Windows. The runtime directory gives the binaries the same Windows integrity level as other viewer components. Source edits rebuild the host and reload the page in the existing desktop window. Both modes use loopback port 5217 by default, so one mode can own the local live collectors at a time.

The launcher project owns the Windows bundle and its install. `dotnet msbuild Native/Launcher/PerformanceViewer.Launcher.csproj -t:ViewerPackage -p:ViewerVersion=<version> -p:ViewerPackageOutput=<folder>` builds a versioned ZIP. From the viewer checkout, on the signed-in Windows desktop, install or update both modes and pin them to the taskbar:

```powershell
dotnet run --project Native/Launcher -- install --mode Both --package 'C:\Downloads\PerformanceViewer-win-x64.zip'
```

**Performance Viewer (Source)** runs from the checkout in the current directory. Use `--source-checkout` to point it at a different checkout. **Performance Viewer (Package)** runs from the ZIP. To update both, rerun the same command with the new ZIP. Existing pins keep their position and launcher path. The first pin for each mode uses the Windows 11 taskbar in the signed-in session. The `Package` and `Source` modes remain available for separate installs.

The shell and launcher declare their own versions in their project files. Each mode has an installation record that selects its shell and release or checkout. The launcher updates the shell selection at install time, and the shell checks the web host's startup protocol. Normal desktop launches request Windows elevation for file I/O tracing when needed. Declining the prompt opens the viewer with CPU usage and disk counters available. Creating a taskbar pin does not start the collector.

- **CPU** and **Disk** share a bottom details pane, a search field, guest selection, and ranking options. Details start open and all discovered guests start checked. Search filters the sampled rows before ranking them.
- Double-click a card or use **Scope to this**. System, host, VM and WSL scopes follow across CPU and Disk. A VM scope includes its backing files across storage volumes. Disk, VHDX, guest device and logical processor drill-downs stay in their own pane.
- CPU and Disk use the same overview layout, with current readings at left and their history at right. Keep formatting changes aligned across both views.
- **View settings → Display limits → Table band %** starts at 10. Enter a whole percent from 1 to 100, or clear it to see ranked rows without bands. The sorted column supplies the scope total, including rows hidden by search or the detail row limit. Disk bands can use host throughput, guest file throughput, or operation counts. Each row stays in the band where its cumulative share starts. The band header shows the actual share of its rows, and the table states how much of the total falls outside the list. Guest CPU percentages require one guest, and host CPU percentages require one host.
- Disk lists keep attribution gaps in the totals and show their rates above the rankings. **Disk filters → Show disk attribution gaps** includes those rows in the lists. Named paths can still show Windows kernel activity.
- The Windows Forms viewer fetches command lines for displayed processes. Hover over the command line to read it in full. Exited or protected processes can have no command line available.
- Right-click a process or path row and choose **Copy row** to copy its displayed values with their column labels.
- On **CPU**, **Host CPU** ranks Windows processes and guests against host CPU capacity. Guest impact is the measured VM CPU budget apportioned by the guest process's share of busy CPU. **Guest CPU share** shows that share on its own. WSL distros share one VM CPU budget. A guest with no usable host budget can still show guest CPU usage. CPU chart segments show Windows, all guests, and hypervisor overhead when Hyper-V counters are available.
- On **Disk**, live Windows file rates cover the time since the previous sample. The details header shows the sample length, normally about 10 seconds. The graph retains up to 60 sample points. Device counters provide active time and their own rates. **Guest MiB/s** uses the guest's measurement window and includes cached I/O. Read and write rates and operation counts retain unmatched host I/O.
- Enable **Busy folders** under **Inside volumes** to see busy folders inside their volume cards. Double-click a folder or use its scope button to see its subfolders, timeline, and details. **Min folder share of host I/O %** defaults to 1%. A folder appears when its captured reads plus writes, including all subfolders, exceed that share of its Windows host's captured bytes in the same sample. **Paths** and **Processes** still rank individual rows and use the configured percentage bands.
- **Disk cards** thresholds control which cards are shown. VHDX cards are on by default. VHDX cards use the transfer threshold because active time is available only for Windows disk counters. Disk scope applies to the overview and detail tables. The default disk population is mounted disks and Storage Spaces virtual disks. **Include all disks** includes backing-drive requests, which can overlap virtual disk traffic and may have no file key.

Publish with the .NET 10 SDK on Windows.

```powershell
dotnet publish PerformanceViewer.csproj -c Release
```

The Windows x64 executable is under `bin/Release/net10.0-windows/win-x64/publish/` and uses the .NET 10 Desktop Runtime. Run elevated for Windows file I/O tracing and Hyper-V inventory. Hyper-V guests use Windows OpenSSH and the configured AI Fleet cluster SSH identity. Linux CPU sampling uses a POSIX shell, `awk`, and `getconf`. Guest disk attribution uses Python 3, bpftrace and Linux tracing access. Hyper-V SCSI slots support ext4. The guest root sampler supports ext4 and Btrfs. Hyper-V samples use noninteractive sudo and the guest's installed bpftrace. WSL disk attribution targets the root VHDX of a running distro. On its first sample, the viewer verifies and caches a pinned bpftrace release as the distro root user. If Python 3 is missing, it installs it automatically on distros with apt-get.

## Configuration

The guest samplers are their own repositories, embedded as resources from their checkouts (MSBuild properties `GuestSamplerPythonRoot`
and `GuestSamplerShellRoot`, defaulting to the sibling checkouts `../ai-fleet-guest-sampler-python` and `../ai-fleet-guest-sampler-shell`;
the package image takes them from its `with` inputs): `joshmouch/ai-fleet-guest-sampler-python` holds `GuestDiskIo.py` and its Btrfs
check, `joshmouch/ai-fleet-guest-sampler-shell` holds `GuestCpu.sh` and `GuestCommands.sh`. A build needs both checkouts.

On a Linux guest with a Btrfs root, run `python3 GuestDiskIo.py root` (in the ai-fleet-guest-sampler-python checkout) with tracing privileges for one six-second sample. `python3 GuestDiskIo.py loop root` streams successive samples, and bare `loop` streams every Hyper-V SCSI disk of the guest. A loop keeps one bpftrace attached for its whole run and prints each interval from it; it never starts a tracer per sample. Attaching and detaching the ext4 kretfunc probes every six seconds crashed a cluster guest kernel. On OrbStack the same entry point can run through `orb -m <machine> -u root python3 - root < GuestDiskIo.py` on the Mac. It resolves the guest-visible path under the root subvolume and reports logical read/write bytes and completed operations per guest PID. These include cache hits. Shared virtual block-device traffic can span several guests and is excluded from this sample.

Guest sampling connects to each VM as `fleet@<vm-name>.<domain>`. The domain has no default. Set it with the `PERFORMANCE_VIEWER_GUEST_DOMAIN` environment variable, or with `guestDomain` in `%LOCALAPPDATA%\AIFleetPerformanceViewer\settings.json`:

```json
{ "guestDomain": "your-tailnet.ts.net" }
```

Without it the viewer still shows host CPU and disk activity, and guest views report that the domain is not configured. `NODES_SSH_KEY` overrides the SSH identity path.

## Install

```powershell
winget install OpenAgency.AIFleet.PerformanceViewer
```

Released under the MIT License.

### Linux guest file activity in the web viewer

Add a guest to the web host's existing `Sources` array alongside its Mac or Windows collector. Set `GuestOf` to the host name emitted by that collector, and `Name` to the guest name. For example, for an OrbStack guest:

```json
{
  "Name": "kube-worker-3",
  "GuestOf": "josh-mac",
  "Command": "orb",
  "Arguments": ["-m", "kube-worker-3", "-u", "root", "python3", "-", "loop", "root"]
}
```

The server sends its bundled Linux sampler to the command over stdin. The same source can run over SSH with a remote Python interpreter that can attach the filesystem probes. In Disk, select **File** and sort by **Guest total**, **Guest read**, or **Guest write**. Host impact and guest file activity have separate totals. A guest using a shared backing device has no individually measured host share, shown as a dash. Deselect the guest to hide its rows.
