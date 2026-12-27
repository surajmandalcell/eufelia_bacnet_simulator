# Contributing to Eufelia BACnet Simulator

## Report a problem

Say which tool you used, what you did, what you expected and what happened. Add:

- the command you used to start the simulator
- the template, if you wrote your own
- a Wireshark capture of UDP 47808, if the problem is on the wire

Captures from a live building can hold site names and addresses. Record the problem
against the simulator or remove those details first.

## Build and test

You need the .NET 10 SDK. Run these from the root of the repository.

```sh
dotnet build -c Release
dotnet test -c Release
```

The tests start the real program and talk to it over UDP and HTTP on loopback, on free
ports. They run beside another BACnet program.

## Where things are

The BACnet library lives in `src/Eufelia.Bacnet`. The folders below are in
`src/Eufelia.BacnetSimulator`. Both projects use only the .NET runtime libraries.

| Folder | What it holds |
| --- | --- |
| `Behaviors` | The 9 behavior functions and the formula compiler |
| `Catalog` | Vendor controllers, their physics and the faults |
| `Protocol` | BACnet services, segmentation, BBMD and trend logs |
| `Runtime` | Web console, API and host telemetry |
| `Simulation` | The simulated clock |
| `Templates` | JSON sites, presets and validation |

## Rules for a change

- Treat every packet and request as hostile. Check lengths before you read.
- Warnings are errors.
- Give every list, log and history a size limit.
- Label simulated data as simulated.
- Fault traffic never leaves the computer as a broadcast.
- The console is one page without outside files. Do not add a CDN, font or script.
- Add a test that fails without your change.

## Add a behavior function

1. Compile it in `Behaviors/BehaviorCompiler.cs`, and reject bad settings with a clear message.
2. Add its fields to `KINDS` in `Runtime/LabPanelJs.cs`, so the console can edit it.
3. Test one normal value, one limit and one rejected setting.
4. Add a row to the table in `README.md`.

## Add a controller

Add it in `Catalog/VendorCatalog.cs` with the real vendor ID and the point names from
the manufacturer's public documentation. Say in the pull request where they come from.

By contributing, you agree that your work is released under the [MIT License](LICENSE).
