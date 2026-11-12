# PaperTracker (native UDP) on Linux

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
