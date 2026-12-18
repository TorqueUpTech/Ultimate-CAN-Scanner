# Ultimate CAN Scanner

A Windows WPF (.NET 8) CAN-bus tool with Ixxat, OBDX, J2534 and GVRET backends. Four adapter
backends are selectable at runtime
(**Adapter** picker on the connection bar): the **Ixxat VCI4 .NET API** for HMS Ixxat
USB-to-CAN V2 adapters, the **OBDX Pro** scantool over its DVI protocol, any
**SAE J2534** PassThru device via its installed vendor DLL, and any **GVRET / ESP32RET**
device (the firmware SavvyCAN talks to) over USB serial or WiFi.

## Features

- **Pluggable adapters** behind one `ICanAdapter` interface: Ixxat VCI4, OBDX Pro
  over USB virtual-COM / WiFi TCP / BLE, a generic **J2534** PassThru tool, or a
  **GVRET / ESP32RET** device (SavvyCAN-compatible) over USB serial / WiFi TCP. Pick the
  backend, then the device.
- Enumerate and connect to any installed VCI device (USB-to-CAN V2, etc.)
- Selectable bit rate (10 kbit … 1 Mbit) and listen-only mode
- Live receive trace with hardware timestamps (RX + self-received TX), with an **auto-scroll** toggle
- **CAN ID filter**: focus on just the CAN IDs you care about — an allowlist (show only listed
  IDs) or blocklist (**Exclude**). Accepts space/comma-separated hex IDs with an optional `0x`
  prefix and inclusive ranges, e.g. `100 7E8 700-7FF`. It trims the trace grid **and gates log
  replay** — filtered-out IDs aren't replayed onto the bus / over TCP. Logging and the live
  gauges still see every frame
- Transmit standard (11-bit) or extended (29-bit) data/RTR frames
- **Auto-transmit / repeat** of a raw frame or a DBC signal at a configurable interval (ms)
- On-the-fly decode: **DBC** database (loaded at runtime) with **J1939** as a fallback
- **DBC transmit**: pick a message → signal → physical value; the value is scaled/packed per the DBC and sent
- **Multi-signal TX list**: queue several signals (**Add to list**), then **Send All** or **Repeat All**.
  Signals sharing a CAN ID are packed into one frame; different IDs send as separate frames and, when
  repeating, as separate cyclic streams. Values are editable inline in the list
- **Rolling counters**: tick **Roll** on a TX-list entry (auto-ticked for counter-named signals) to send
  it as an alive/rolling counter — every transmitted frame increments it and it wraps at the DBC min/max.
  Queue the counter alongside the message's data signals and **Repeat All**; the counter advances each frame
- CSV trace logging
- **Log playback**: open a captured CSV trace and either *view* all frames at once, *replay* them
  into the grid at recorded timing (offline), or *replay onto the CAN bus* at recorded timing —
  with a speed multiplier and Play/Pause/Stop (ported from the Python DBC-Tool's log viewer)
- **Graph view**: a **Graph** toggle plots decoded signals from the loaded log on a time axis
  (ScottPlot, pan/zoom/autoscale). Pick signals from the checklist; needs a DBC loaded to turn
  frames into numeric signals
- **ECU PIDs (broadcast CAN + EFILive user DMA PIDs)**: one channel list with two sources. **CAN** rows are
  the ECM's broadcast signals decoded with a DBC (default `G:\My Drive\DBC-Files\GMW3119-PPEI25.dbc`, **DBC...**
  to change); they are logged passively, so a CAN-only log sends nothing to the ECU. **My usual** ticks the
  broadcast equivalents of a typical EFILive E38 log (RPM, ECT, IAT, MAP, throttle, pedal, VSS, oil pressure,
  volts, torque, trans temp/gear, fuel level, AEM/dual wideband) under both the VZ-era and Global-A names;
  channels the car never sends keep their graph hidden and are left out of the CSV. Ticks, DBC and OS are
  remembered in `%AppData%\UltimateCanScanner\ecu-pids.json`. **ECU** rows are the module's factory PIDs, read
  from the installed EFILive PID map (`EFILive\V8\Config\<ctrl>.pmm`, EFILive's chained byte cipher, decrypted at
  load; descriptions from `Documents\Pid Descriptions\<ctrl>_Desc.txt`): SAE mode `$01` PIDs (RPM `$0C` ...) and GM
  enhanced `$22` DIDs (KNKRET `$12D9`, AIRPERSEC `$12E0`, INJPWB1 `$12C3` ...), with scaling, signedness and
  packet bit fields (BRKR `$1124` -> BPSW bit 2). They ride the same `$2C`/`$AA` stream as the user PIDs (no `$2D`
  needed); each is read once at Start and any the ECU refuses is skipped and named. "My usual" also ticks the
  non-broadcast log channels (spark, knock, fuel trims, EQ ratio, airflow, injector pulse). EFILive's state-encoded
  enums are not in the decryptable map, so those PIDs show the raw number. **USER** rows: the tab reads EFILive's own user-PID files
  (`Documents\EFILive\V8\User Defined PIDs\E38.ini` / `E40.ini` / `T43.ini` + `SED.ini`), lists every
  PID that has a RAM address for the chosen OS (**Detect** asks the module, `$1A C1`), and logs the ticked
  ones live, one strip chart per PID, with **Save CSV**. It logs the way EFILive does DMA PIDs: `$2D`
  DefinePidByAddress maps each address to a dynamic PID `$FExx`, `$2C` packs them into DPIDs (up to 5 x 7
  bytes), and `$AA` schedules them so the module streams UUDT frames (ECM 0x5E8, TCM 0x5EA) on its own;
  if streaming is refused it polls `$22` instead. Tester-present (`0x101 FE 01 3E`) runs while logging, and
  Stop sends `$AA 00` + `$20`. SED enums show as text; PKT sub-PIDs are decoded from their parent's bits.
  Needs a connected adapter at 500 kbit/s, not listen-only
- **Live Gauges**: a **Live Gauges** tab turns decoded signals into human-friendly gauge cards
  (big value + unit + a bar scaled to the DBC min/max) that update in real time from the live
  bus *or* from playback. Tick each CAN ID to watch its signals, then **untick individual
  signals** of that ID you don't want as gauges; needs a DBC loaded. By default a gauge holds
  its last value when a message stops arriving; tick **Blank gauges when stale** to clear it to
  "—" after ~1.5 s of silence instead

## Requirements

- Windows x64
- **Ixxat VCI driver** installed (`C:\Program Files\HMS\Ixxat VCI`) — already present on this machine
- **.NET 8 SDK** (only the runtime is currently installed — see Setup)

## Setup

```powershell
# 1. Install the .NET 8 SDK (one-time)
winget install --id Microsoft.DotNet.SDK.8 -e

# 2. Restore the Ixxat.Vci4 NuGet package and build
dotnet build src\IxxatCanTool.csproj -c Release

# 3. Run
dotnet run --project src\IxxatCanTool.csproj -c Release
```

## Project layout

| Path | Purpose |
|------|---------|
| `src/Can/ICanAdapter.cs` | The adapter contract (connect / send / cyclic / RX+error events) the UI targets. |
| `src/Can/CanAdapters.cs` | Enumerate + construct the concrete backend for a `CanAdapterKind`. |
| `src/Can/CanBusService.cs` | Ixxat VCI4 backend: enumerate, connect, RX thread, TX. All vendor types confined here. |
| `src/Can/Obdx/ObdxDvi.cs` | OBDX Pro DVI byte protocol: checksum, command builders, streaming frame parser (pure, tested). |
| `src/Can/Obdx/ObdxCanAdapter.cs` | OBDX backend: ELM→DVI handshake, raw-CAN init, RX pump, TX, software-timer cyclic. |
| `src/Can/Obdx/ObdxTransports.cs` | OBDX byte pipes: USB virtual-COM (`SerialPort`) and WiFi (`TcpClient`). |
| `src/Can/J2534/J2534Native.cs` | SAE J2534 v04.04 constants, `PASSTHRU_MSG` layout, and the vendor-DLL loader (`J2534Library`). |
| `src/Can/J2534/J2534Registry.cs` | Enumerate installed J2534 drivers from `HKLM\SOFTWARE\PassThruSupport.04.04` (64- and 32-bit views). |
| `src/Can/J2534/J2534CanAdapter.cs` | J2534 backend: load DLL, raw-CAN connect, pass-all filters, RX pump, TX, software-timer cyclic. |
| `src/Can/Gvret/GvretProtocol.cs` | GVRET binary wire protocol: SETUP_CANBUS / BUILD_CAN_FRAME encoders + the inbound-stream frame parser (pure, tested). |
| `src/Can/Gvret/GvretTransports.cs` | GVRET byte links: USB virtual-COM (`SerialPort`) and WiFi (`TcpClient`). |
| `src/Can/Gvret/GvretCanAdapter.cs` | GVRET/ESP32RET backend: binary-mode handshake, KEEPALIVE probe, CAN0 setup, RX pump, TX, software-timer cyclic. |
| `src/Can/CanDeviceInfo.cs` | Adapter-agnostic device descriptor (`Adapter` + opaque `Key`). |
| `src/Can/CanFrame.cs` | Driver-agnostic frame model. |
| `src/Can/CanIdFilter.cs` | Immutable RX trace filter: parse hex IDs/ranges + include/exclude membership test. |
| `src/Decoding/J1939Decoder.cs` | 29-bit ID → J1939 fields + known-PGN table. |
| `src/Decoding/DbcDecoder.cs` | Loads a DBC, decodes frames to signals, exposes messages for TX. |
| `src/Decoding/DbcMessageInfo.cs` | UI-facing DBC message/signal wrappers + TX signal packing. |
| `src/Logging/TraceLogger.cs` | Thread-safe CSV trace writer. |
| `src/Logging/LogFile.cs` | Reads a captured CSV trace back into `CanFrame`s (can-trace, IXXAT canAnalyser3 export + legacy GM formats) for playback. |
| `src/ViewModels/MainViewModel.cs` | UI state, commands, frame buffering, playback + graph series. |
| `src/ViewModels/PlotSignal.cs` | One plottable signal time-series (times/values + selection flag). |
| `src/ViewModels/LiveSignal.cs` | One live gauge: latest value + DBC/observed range for the bar, plus a per-signal `IsSelected` pick. |
| `src/ViewModels/LiveMessageGroup.cs` | A CAN ID (DBC message) that can be enabled to show its gauges. |
| `src/ViewModels/TxSignalEntry.cs` | One queued signal (message + signal + editable value) in the multi-signal TX list. |
| `src/Diag/EfiLivePidFile.cs` | Parses EFILive user-PID INI files ([Dma], [Dma_OS], [Dma_Addr]) + SED.ini into a `PidCatalog`. |
| `src/Diag/PidValue.cs` | Raw bytes -> engineering value (UNM/SNM/FLT scaling, invert flag, sub-PID bit ranges, SED text). |
| `src/Diag/GmlanDmaLogger.cs` | GMLAN DMA logging session: `$2D`/`$2C`/`$AA` streaming with `$22` poll fallback, minimal ISO-TP. |
| `src/ViewModels/EcuPidViewModel.cs` + `src/Controls/EcuPidView.xaml` | The ECU PIDs tab (PID list, run controls, strip charts, CSV). |
| `src/MainWindow.xaml` | WPF UI (Trace tab + Live Gauges tab). |

## Notes / next steps

- **Adapters** are chosen at runtime via the connection-bar picker. `CanBusService`
  (Ixxat VCI4), `ObdxCanAdapter` (OBDX Pro) and `J2534CanAdapter` (generic J2534) all
  implement `ICanAdapter`; the view model holds one `ICanAdapter` and swaps it
  (`EnsureBusKind`) when the picker changes. `CanDeviceInfo` carries an opaque `Key` per
  backend (VCI object id, `serial:COM5` / `tcp:host:port`, or the J2534 driver DLL path).
- **J2534 backend** (`src/Can/J2534/`) drives any SAE **J2534-1 (v04.04)** PassThru tool.
  Drivers are discovered from the registry (`HKLM\SOFTWARE\PassThruSupport.04.04`) — each
  device's `Name` and `FunctionLibrary` DLL path — and the chosen DLL is loaded by path at
  runtime (`NativeLibrary` + delegate P/Invoke of `PassThruOpen/Connect/ReadMsgs/WriteMsgs/
  StartMsgFilter/…`), so one build supports every installed tool with no per-vendor NuGet.
  On connect it opens a raw **CAN** channel (protocol 5) at the selected bit rate and
  installs pass-all filters for **both 11- and 29-bit** IDs (J2534 blocks all RX until a
  filter is set). RX runs on a background thread that reads a batch of `PASSTHRU_MSG`s from
  one reused unmanaged buffer and pulls each frame's fields by offset (no full 4152-byte
  struct copy per frame); the CAN ID is the first 4 payload bytes, big-endian. TX is
  mirrored into the trace and cyclic TX uses a software timer over the `Send` path (so
  repeats echo into the grid), matching OBDX — `SupportsScheduler = false`.
  **Caveats:** this process is **x64**, so only 64-bit vendor drivers load — 32-bit-only
  drivers are still *listed* (so you see the device) but marked unusable and raise a clear
  error on connect. SAE J2534-1 has **no standard listen-only** CAN mode, so ticking
  Listen-only connects in normal mode and reports that in the status bar (the tool will ACK).
- **GVRET backend** (`src/Can/Gvret/`) drives any **GVRET / ESP32RET** device — the
  open-source firmware SavvyCAN speaks to — over the GVRET **binary serial protocol**, across
  USB serial or WiFi TCP (ESP32RET SoftAP default `192.168.4.1:23`). On connect it sends
  `0xE7 0xE7` to switch the device from its text/LAWICEL console into binary mode, probes with a
  `KEEPALIVE` (fails Connect if nothing replies), then enables **CAN0** at the selected rate via
  `SETUP_CANBUS` (speed packed with the valid/enabled/listen-only flag bits, CAN1 left off). A
  background thread feeds the inbound stream to `GvretFrameParser`, a resilient state machine that
  stays byte-aligned by knowing every reply's length (frames are variable via their length nibble;
  KEEPALIVE/TIME_SYNC/params/numbuses are fixed) and resynchronises on an unknown marker. Frames
  arrive as command `0x00` (micros timestamp, ID with bit 31 = extended, `len|bus` byte, data);
  TX uses `BUILD_CAN_FRAME` and is mirrored into the trace (no self-reception), and cyclic TX uses
  a software timer, so `SupportsScheduler = false`. The wire encoders and parser are unit-tested
  against the collin80/GVRET + SavvyCAN reference; RTR transmit isn't supported by the protocol.
- **OBDX Pro backend** speaks the DVI byte protocol (`ObdxDvi`, verified against the
  manual's worked hex). On connect it does the ELM→DVI handshake (`ATE0`, `DXDP1`), then
  puts the tool in **raw** mode for reverse-engineering: monitor-all (clear filters),
  **auto ISO-TP reassembly OFF** and **auto write-formatting OFF** — otherwise multi-frame
  traffic is merged and TX gets an injected length byte. Timestamps are taken on arrival;
  cyclic TX uses a software timer (the OBDX's 8 hardware periodic-frame slots are a future
  optimisation, so it reports `SupportsScheduler = false`).
- **OBDX transports** (`ObdxTransports.cs` + `BleObdxTransport.cs`): **USB** virtual COM,
  **WiFi** TCP (SoftAP `192.168.4.1:23`), and **BLE** via the Nordic UART Service it
  advertises (service `6E400001-…`, write `…0002`, notify `…0003`; no pairing). BLE uses
  the WinRT Bluetooth APIs, which is why the app targets `net8.0-windows10.0.19041.0`.
  Caveat: `Connect` is synchronous, so a BLE scan/connect briefly blocks the UI (up to a
  few seconds) — making connect async is a future improvement.
- The app pins itself to **x64** to match the 64-bit VCI driver DLLs.
- The J1939 PGN table is intentionally small; extend `KnownPgns` as needed.
- **DBC transmit** (single signal) sends the chosen signal in a payload sized to the
  message DLC; all *other* signals in that message are left at zero. To populate several
  signals of a frame (or drive several CAN IDs at once), use the **TX list**: queued
  entries are grouped by CAN ID and each group's signals are packed into one frame via
  `DbcMessageInfo.EncodeSignals` (later entries win on overlapping bits). **Repeat All**
  opens one cyclic stream per distinct ID — the bus layer already keyed cyclic messages by
  handle (`_cyclic`/`_softCyclic`), so multiple simultaneous streams need no driver change;
  only the VM had serialized them. **Stop** (any Repeat button) tears down every stream.
- **Repeat / auto-transmit** uses the adapter's hardware cyclic scheduler
  (`ICanScheduler`), so cycle timing is realised on the device, not by a software
  timer — no jitter. The ms interval is converted to scheduler ticks from the
  socket's `ClockFrequency` / `CyclicMessageTimerDivisor`. One stream runs at a
  time (raw *or* DBC signal); starting one stops the other. If an adapter reports
  no scheduler support, Repeat reports it in the status bar.
- **Rolling counters**: a TX-list entry with **Roll** ticked is sent as an alive/rolling
  counter. Because a fixed-payload cyclic stream (hardware scheduler *or* software timer) can't
  advance a counter, any CAN ID whose group contains a roller is driven instead by a dedicated
  VM timer (`RollTick`): each period it re-packs the frame with the counter at its current value
  (other signals in the group are read live from the list, so their edits still apply), sends it,
  then advances every counter — count `Minimum`→`Maximum`, step = the signal's DBC `Factor`,
  wrapping back to `Minimum` (bit-width fallback if the DBC declares no range). Groups **without**
  a roller keep using the adapter's cyclic scheduler as before. Which signals roll is decided by a
  name heuristic (GM suffixes `RollCnt`/`RolngCnt`/`RlgCnt`/`Cntr`/`…RC`, `…Src` excluded) that
  pre-ticks the box, plus a manual per-entry override. The rolling list reference is swapped, never
  mutated, so the timer thread iterates it lock-free.
- **Live value updates while repeating**: editing the raw data box, the DBC signal
  value, or a TX-list entry value **updates the running cyclic stream in place** — no
  stop/start. `ICanAdapter.UpdateCyclic(handle, data)` swaps the payload a stream sends:
  the software-timer backends (OBDX, J2534, and the Ixxat fallback) hold the payload in a
  `volatile` slot the timer reads each tick, so a swap is atomic and lock-light; the Ixxat
  hardware scheduler stops the `ICanCyclicTXMsg`, rewrites its bytes and restarts it. The VM
  routes an edit only to the matching stream (it tracks which source — raw / DBC signal / TX
  list — is repeating), re-encoding DBC values against the signal pinned when Repeat started
  and re-packing a TX-list frame from its group's current entry values. The stream's **ID and
  interval are fixed** for its lifetime — changing those still needs a stop/start.
- **CAN ID filter** (`src/Can/CanIdFilter.cs`) trims what the trace grid shows *and* gates log
  replay. For the live trace and *Replay → grid* it is applied where frames are buffered for
  display; for ***Replay → bus* and *Replay → TCP* it also gates emission** — a filtered-out ID
  is not transmitted onto the bus or broadcast over TCP, not just hidden from the grid. CSV
  logging and the live gauges still receive every frame (gauges stay live even for IDs skipped
  from replay). The filter text compiles to an immutable `CanIdFilter` (a set of inclusive
  `[lo,hi]` ID ranges plus include/exclude mode) that is swapped into a `volatile` field on the
  UI thread and read lock-free on the RX/playback thread. IDs are masked to 29 bits, so driver
  flag bits never affect matching; malformed tokens are skipped so live typing never throws.
- The trace grid is fed by a **50 ms batched flush** (`ConcurrentQueue` drained by
  a `DispatcherTimer`) instead of one UI update per frame. This keeps buttons
  responsive under heavy bus load (previously a fast bus posted `Normal`-priority
  updates that outranked and starved `Input`, freezing the UI).
- **Log playback** auto-detects the file layout: the `Time(s),Dir,ID,Type,DLC,Data`
  header (what this tool writes) selects the can-trace parser — 29-bit IDs carry a
  trailing `x` and data is contiguous hex; the quoted IXXAT **canAnalyser3** trace
  export (`"Bus","No","Time (abs)","State","ID (hex)","DLC","Data (hex)","ASCII"`)
  selects the canAnalyser parser — fields are double-quoted and the "No" counter
  carries a thousands-separator comma, both handled by the quote-aware CSV split;
  anything else falls back to the legacy GM format (`HH:MM:SS` timestamp +
  space-separated hex). Banner / metadata / blank lines before the header row (e.g.
  the `Start Time` line an IXXAT MiniLog export puts first) are skipped — the first 50
  lines are searched for a header, stopping early at the first legacy GM data row.
  Pacing uses inter-frame
  timestamp deltas divided by the speed multiplier; `Task.Delay` resolution (~15 ms
  on Windows) means very tight traces play back slightly coarser than recorded. The
  **Loop** toggle repeats a paced run from the first frame until Stop (loops run
  back-to-back; re-read each pass so toggling mid-run ends after the current pass;
  *View* ignores it).
  *View* mode dumps every decoded frame into the grid (which keeps the most recent
  5 000 rows like the live trace). *Replay → bus* re-transmits via the normal `Send`
  path, so frames echo back into the grid via self-reception and are logged if a
  trace log is running. *Replay → TCP* broadcasts each frame over TCP in the 13-byte
  RawCanWire format (`src/Tcp/`) instead of onto the bus — feeding the Can-Display
  dash sim with no adapter (same wire format and `127.0.0.1:51729` port as the
  CAN-Replay tool).
- **TCP broadcast server** (`src/Tcp/TcpFrameServer.cs`): the **TCP Server** toggle in
  the playback bar starts/stops a loopback listener on `127.0.0.1:51729`; the status
  text shows the attached client count. Choosing *Replay → TCP* and pressing Play
  auto-starts it if needed and leaves it up across passes, so a connected dash sim
  isn't dropped between plays (only the **TCP Server** toggle or app exit stops it).
  The byte layout: byte 0 = DLC | `0x80` extended flag, bytes 1-4 = 32-bit big-endian
  ID, bytes 5-12 = zero-padded data.
- **Graph view** builds its series once at log load: every frame is DBC-decoded to numeric
  signal values (`DbcDecoder.DecodeSignals`) and grouped per `message·signal` into time-series.
  It needs a **DBC loaded** before opening the log; J1939 only yields ID transport fields
  (PGN/SA), no numeric SPNs, so it contributes no plottable signals. Rendering uses
  **ScottPlot.WPF**.
- The chart has two behaviours: while **Replay → grid** is playing it sweeps **live**, drawing
  each selected signal only up to the current playback time over axes pinned to the full log
  range (a `DispatcherTimer` at ~15 fps clips the precomputed arrays via a binary search —
  `MainWindow.CountUpTo`). Pausing freezes the sweep; stopping (or any other mode) shows the
  **whole static curve** with autoscale, like DBC-Tool. The live sweep is intentionally scoped
  to grid replay; bus replay still shows the static chart.
- CAN-FD is a natural follow-up (the VCI API exposes `ICanControl2` /
  `ICanChannel2`, and DbcParserLib carries 64-byte payloads).
