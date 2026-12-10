# PaperTracker (native USB / UDP) on Linux

## Direct USB mode

Connect the PaperTracker hardware (or its USB hub) directly to the PC. The
headset app, official desktop client, `papertrackerd` and v4l2loopback are not
needed. Close any other program using the tracker's serial ports first.

Refresh the camera list and select:

- `PaperTracker Face (USB)`
- `PaperTracker Left Eye (USB)` / `PaperTracker Right Eye (USB)`

The capture backend is **PaperTracker USB**, not **Serial Camera**. Although
these devices expose CDC ACM serial ports, their framing is different from the
generic Babble serial protocol.

Auto-detection uses USB vendor `0425`, products `0001` (face), `0002` (left)
and `0003` (right). It only reads sysfs; unrelated serial ports are not probed.
The role addresses below resolve the current port at start and on reconnect,
so `/dev/ttyACM*` renumbering does not change the saved camera role:

```text
paperusb:///face
paperusb:///left
paperusb:///right
```

An explicit port can also be selected, for example:

```text
paperusb:///dev/ttyACM3
```

When multiple devices have the same role, enumeration uses explicit ports
instead of guessing. Explicit port addresses do not follow renumbering.

The default wake requests **`L=50` for face, left eye and right eye**, including
explicit serial-port addresses. A custom address may override this with a
value from 0 to 100, for example `paperusb:///left?light=10` or
`paperusb:///face?light=0`. Check the returned `light` in the
log. **Firmware may ignore this setting:** the tested H3-T1 face device
reported `light=100` even with `L=0`. This is not an LED-off guarantee.
This backend does not change saved frame-rate settings or send camera reset
or firmware-update commands.

The current account needs read/write access to the serial devices. On Arch,
check the device permissions and membership of the `uucp` group. This backend
does not elevate privileges or modify permissions.

The reader retries the known wake command once per second, reconnects after
disconnect/stall, and hands JPEGs to the same bounded newest-frame decoding
worker used by UDP. USB and UDP can coexist; do not select the same physical
USB device for two captures.

### Verified USB wire format

Verified on 2026-12-10 with H3-T1 (`3.1.0.0.23`), H4-T2 (`4.2.0.0.23`) and
H4-T3 (`4.3.0.0.23`). All three returned 320×240 JPEGs. This does not establish
compatibility with older framing or the 2026 Edition.

- Serial configuration: 921600 baud, 8N1, no hardware handshake.
- Opening may produce `\r\nTINYUSB_CDC_INIT_OK\r\n`; commands sent too early
  can be ignored.
- Wake: ASCII `WAKE,L=<0..100>,F=40\r\n`. The fixed `F=40` was recovered from
  the official 7.4.0 client's command builder; its full semantics are not
  assumed. Actual observed rates differed between face and eye devices.
- Start magic: hex `DEADBEEFCAFEBABE1234567887654321` (16 bytes).
- Outer header after magic: 18 bytes. The payload length is a little-endian
  u32 at frame offset 22. Other header fields remain opaque.
- Payload: `FTV2`, u32 LE JSON length, u32 LE JPEG length, UTF-8 JSON, JPEG.
- End magic: hex `FF00FF00AA55AA5511223344EEDDCCBB` (16 bytes).

The parser validates both lengths, both magics, JPEG SOI/EOI and a 1 MiB
payload bound. Tests cover arbitrary read boundaries, startup text, combined
frames, malformed lengths, corrupt frames and resynchronization. No
proprietary model weights are needed or extracted.

For an explicitly opted-in live test (opens all three connected devices,
requests the default `L=50`, decodes without saving images, then stops and restarts):

```bash
BABALLONIA_TEST_PAPER_USB=1 dotnet test src/Baballonia.Tests \
  -c Release --filter FullyQualifiedName~PaperUsbHardwareTests
```

### Module deployment

The capture plugin belongs in `Modules/Baballonia.PaperTrackerCapture.dll`.
USB device discovery lives in the shared `PaperTracker.Protocol.dll`, which
stays in the application root. Desktop enumeration must not directly reference
types from a capture plugin: that plugin is not on the host's default load path.
`PaperModuleLayoutTests` recreates this layout, enumerates before loading the
plugin, and then checks that both USB and UDP capture factories load from
`Modules/`. It does not require connected hardware.

Sources: locally available official 7.4.0 client and `~/paper/REPORT.md`
(command leads), followed by direct USB experiments against the three devices.
Official distribution: <https://www.papertracker.top/downloads>.

This fork can receive the PaperTracker Android app directly over UDP. No
v4l2loopback device and no `papertrackerd` process is needed for this path.

## Direct UDP mode

1. Make sure nothing else is listening on UDP **45454** (in particular
   `papertrackerd` from `papertracker-linux`). Both receivers bind the same
   port, so only one can run at a time.
2. Allow UDP 45454 in the firewall.
3. In the headset app, set the PC address to the Linux machine's LAN IP and
   start the bridge.
4. In Baballonia, pick:
   - `PaperTracker Face (UDP)` for the face camera
   - `PaperTracker Left Eye (UDP)` / `PaperTracker Right Eye (UDP)` for the eyes

The module ACKs `PTRACKER_PROBE_V1` with `PTRACKER_ACK_V1` (15 bytes) and
answers from the address the probe arrived on using `IP_PKTINFO`, so
multi-homed hosts work as long as the probe reaches the expected interface.

## LAN discovery

The headset app can find this machine without a manually entered IP. While it
has no server it broadcasts a `lan_network_hint` JSON datagram to
`255.255.255.255:45454` about once per second:

```json
{"service":"papertracker","action":"lan_network_hint","version":2,
 "source_id":"<headset id>","address":"192.168.1.50","prefix_length":24,
 "netmask":"255.255.255.0","gateway":"192.168.1.1","timestamp_ms":0}
```

Baballonia answers with `lan_announce` to the address and port the hint came
from:

```json
{"action":"lan_announce","hostname":"<pc>","client_version":"7.4.0",
 "min_android_version":"2.0.0","target_source_id":"<hint source_id>",
 "address":"192.168.1.10","interfaces":[
   {"address":"192.168.1.10","netmask":"255.255.255.0","prefix_length":24}]}
```

- `target_source_id` must echo the hint's `source_id`; the app ignores
  announces that do not match.
- `interfaces` lists the host's non-loopback IPv4 interfaces, with entries in
  the headset's subnet first. The first entry is also sent as `address`.
- The reply leaves through the interface the hint arrived on (`IP_PKTINFO`), so
  multi-homed hosts work as long as the broadcast reaches the expected NIC.
- The app rejects announces whose `address` is loopback or whose `interfaces`
  do not overlap its own subnet (`no_subnet_match`).
- Replies repeat once per second for five seconds after the last hint, to
  survive lost UDP broadcasts.

Discovery shares the frame socket, so a PaperTracker camera has to be started
before the headset can find the PC. To exercise the responder without a
headset:

```bash
python3 ~/paper/work/tools/fake_hint.py --target 192.168.1.10:45454
```

Custom address form (for a specific NIC or port):

```text
paperudp://192.168.1.10:45454/face
paperudp://192.168.1.10:45454/left
paperudp://192.168.1.10:45454/right
```

If the camera is started before the headset bridge, Baballonia waits up to
30 seconds for the first frame instead of the usual 13 seconds.

## v4l2loopback fallback

The existing `papertracker-linux` daemon can still be used:

- stop the direct UDP cameras in Baballonia first (they release port 45454)
- run `papertrackerd` and use `/dev/video10`, `/dev/video11`, `/dev/video12`
  with the **V4L2 Camera** backend

Both paths are intentionally kept; they are mutually exclusive only while
they are both trying to bind UDP 45454.
