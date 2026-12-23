# Tests of XenoAtom.Mdns

```sh
cd src
dotnet test -c Release
```

No test sends anything into the network of the PC.

## Random tests

A normal run takes the same few seeds each time. Two variables of the environment change that:

| Variable | Effect |
| :--- | :--- |
| `MDNS_FUZZ_MINUTES=30` | Each random test runs for this time, with new seeds. The result says how many inputs it had: add `--logger "console;verbosity=detailed"`. |
| `MDNS_FUZZ_SEED=123` | Repeats one seed. A test that fails says which one it was. |

They use at most 4 processors at the same time. Who changes how a message is read or answered runs `dotnet test -c Release --filter FuzzTests` for at least 30 minutes.
