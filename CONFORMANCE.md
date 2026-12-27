# Eufelia BACnet Simulator

## ASHRAE 135 BACnet/IP implementation summary

What the simulated controllers support on the wire. To run them, read
[README.md](README.md). This simulator is a training and test
tool. It is not certified by a BACnet testing laboratory, and this page is not a formal
protocol implementation conformance statement (PICS).

The devices report protocol version 1, revision 14, and accept APDUs of up to 1476
bytes. `--small-apdu` lowers that limit.

## Services

| Service | Support |
| --- | --- |
| Who-Is, I-Am | Answers Who-Is. Announces every controller at the start and after each template load |
| Who-Has, I-Have | Answers by object name or object identifier |
| ReadProperty | All objects, with array indexes |
| ReadPropertyMultiple | All objects, with `ALL`, `REQUIRED` and `OPTIONAL` |
| WriteProperty | Points, with priorities 1 to 16 |
| WritePropertyMultiple | Points. Writes before the first error stay in place |
| SubscribeCOV | Confirmed and unconfirmed notifications, with or without a lifetime |
| ReadRange | The buffer of a Trend Log, by position, sequence number or time |
| GetEventInformation, GetAlarmSummary, AcknowledgeAlarm | Alarms that the simulated faults raise on their points |
| TimeSynchronization, UTCTimeSynchronization | Shifts the clock of the controller. The simulated building keeps its own time |
| DeviceCommunicationControl | Enable, disable and disable initiation. The password is `eufelia` |
| ReinitializeDevice | Cold and warm start. Releases commands and `Out_Of_Service`. A password is optional |

Any other confirmed service gets a Reject with the reason `unrecognized-service`.

## Objects

| Object type | Access |
| --- | --- |
| Device | Read only |
| Analog Input, Binary Input, Multi-state Input | Read only. `Present_Value` takes writes while `Out_Of_Service` is true |
| Analog Output, Binary Output, Multi-state Output | Commandable |
| Analog Value, Binary Value, Multi-state Value | Commandable by default. A template can make a point read only |
| Schedule | Read only, on lab controllers that have a weekly program |
| Trend Log | Read only. Each controller with an analog input records it once per second for up to one hour |
| Loop, Program | Read only examples on the simulated Delta Controls router |

**Multi-state objects.** `Present_Value`, `Relinquish_Default` and the slots of
`Priority_Array` are unsigned numbers from 1 to `Number_Of_States`. `State_Text` is an
array and exists when the template gives texts. Another datatype gets
`invalid-data-type`, and a state outside the range gets `value-out-of-range`.

**Database_Revision.** It starts at 1 when the program starts and rises by one with
each template load, because a load can change names and object lists. It is not kept
across restarts.

## Priority array

Commandable objects have all 16 slots. A write without a priority goes to slot 16. The
simulated control logic also uses slot 16, and an operator write there holds the slot
until it is released. Writing Null releases a slot, and `Relinquish_Default` applies
when all slots are empty. Minimum on and off times (slot 6) are not simulated.

## Change of value

Analog objects notify when the value moves by `COV_Increment`, binary and multi-state
objects on every change, and all of them when `Status_Flags` change. The site shares
128 subscriptions or 16 times the number of controllers, whichever is greater.
Up to 128 notifications can await confirmation across the site. A confirmed notification is
sent up to four times, three seconds apart. A template load ends every subscription.

## Segmentation

Long replies are sent in segments with a window of 1 when the client accepts them.
Segmented requests are not accepted and get an Abort.

## Router and BBMD

- **Virtual MS/TP router.** Devices behind the router have a network number and a one-byte MAC address. The simulator answers Who-Is-Router-To-Network and routes requests to these devices. There is no serial port, token passing or MS/TP frame.
- **BBMD.** Off by default. `--bbmd` turns on foreign device registration for up to 128 devices, forwarding of their broadcasts and reading of both tables. Write-Broadcast-Distribution-Table is refused.
- **Broadcasts.** Limited and directed broadcasts are received with the default `--bind 0.0.0.0`. A fixed address can limit broadcast reception.

## Not yet implemented

- SubscribeCOVProperty and SubscribeCOVPropertyMultiple
- ReadRange for anything other than a Trend Log buffer
- CreateObject and DeleteObject
- AddListElement and RemoveListElement
- ConfirmedEventNotification and UnconfirmedEventNotification. Alarms can be read, but are not sent
- AtomicReadFile and AtomicWriteFile, so no backup and restore
- ConfirmedPrivateTransfer, UnconfirmedPrivateTransfer and text messages
- Writes to Device properties, schedules and trend logs
- Calendar, Notification Class, File, Accumulator and other object types
- Segmented requests
- BACnet/SC, BACnet/IPv6 and BACnet Ethernet
- Physical MS/TP over RS-485
