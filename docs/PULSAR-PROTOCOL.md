# Pulsar mouse HID protocol (cMouse family)

Observed by attaching [Frida](https://frida.re) to the official Pulsar app (`C:\Program Files\Pulsar\cMouse\Sys64\Pulsar.exe`) and logging its `CreateFileW` / `WriteFile` / `ReadFile` calls, while changing settings by hand. It was verified by sending the same reports from `GamingAutomation.exe` and reading the values back.

Unofficial. Tested on one Pulsar wireless mouse with the 8K receiver. Other models may use other addresses or rate codes.

## Device

| | |
|---|---|
| Vendor ID | `0x3710` (Pulsar) |
| Product IDs seen | `0x5406` = wireless 8K receiver, `0x3506` = mouse on its USB cable |
| Interface | `MI_01`, top-level collection `COL05` (usage page `0xFF02`, vendor-defined) |
| Report length | 17 bytes in, 17 bytes out (output/input reports, no feature reports) |

Open it with `CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, …, FILE_FLAG_OVERLAPPED)`. Sharing works alongside the Pulsar app. Each open handle gets its own copy of the input reports.

## Packet format

```
byte  0     0x08            report id
byte  1     cmd
bytes 2..4  address         (byte 3 = high, byte 4 = low)
byte  5     length          number of data bytes
bytes 6..15 data            zero padded
byte  16    checksum        (0x55 - sum(bytes 0..15)) & 0xFF
```

Replies use the same layout with the same `cmd`.

## Commands

| cmd | Meaning | Data | Reply |
|---|---|---|---|
| `0x01` | handshake (app sends 4 varying bytes at start) | 8 bytes | – |
| `0x02` | "driver connected" flag | `[1]` on, `[0]` off | echo |
| `0x03` | status | – | data[0] = driver-connected flag |
| `0x04` | battery | – | data[0] = percent, data[1] = charging (1/0), data[2..3] = millivolts (big-endian) |
| `0x07` | write memory | address + bytes | ack |
| `0x08` | read memory | address + length | the bytes |
| `0x0e`, `0x12`, `0x17` | seen during app startup, not needed | | |

**Reads (`0x08`) only get answered while the driver-connected flag is on.** The Pulsar app turns it on at startup and off when it exits. A third-party tool should check the status (`0x03`), turn the flag on only if needed, and put it back afterwards.

The mouse must be **awake** for reads and writes. The receiver answers status queries on its own, but memory reads and writes go to the mouse. After a while idle the mouse sleeps: requests then time out, and writes sent at that moment can be lost.

## Polling rate

Address `0x0000`, 2 bytes: `[rate, 0x55 - rate]`.

| rate byte | Polling rate |
|---|---|
| `0x01` | 1000 Hz ✔ verified |
| `0x10` | 2000 Hz ✔ verified (written, read back, and shown as 2000 Hz in the Pulsar app) |
| `0x20` | 4000 Hz ✔ verified |
| `0x02`, `0x04`, `0x08`, `0x40` | probably 500 / 250 / 125 / 8000 Hz (pattern guess, not verified) |

Captured writes:

```
08 07 00 00 00 02 01 54 00 00 00 00 00 00 00 00 ef   -> 1000 Hz
08 07 00 00 00 02 20 35 00 00 00 00 00 00 00 00 ef   -> 4000 Hz
```

Read back:

```
send  08 08 00 00 00 02 00 00 ... chk
reply 08 08 00 00 00 0a 01 54 01 54 00 55 00 55 00 55 92   (rate 0x01 = 1000 Hz)
```

## Battery example

```
08 04 00 00 00 02 37 01 0f 4d ...   55 %, charging, 3917 mV
08 04 00 00 00 02 2d 00 0e f1 ...   45 %, not charging, 3825 mV
```

## Gotchas

- Keep **one** outstanding overlapped read per handle. If a read times out and a new one is started, the abandoned read still completes and swallows the next reply.
- Unsolicited reports (status/battery polls from the Pulsar app's own handle) arrive too. Match replies on `cmd` and address.
- The reference implementation is the `Pulsar` class in [`GamingAutomation.cs`](../GamingAutomation.cs).
