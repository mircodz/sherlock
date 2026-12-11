![Sherlock](./docs/img/logo.svg)

Sherlock is a terminal-first memory profiler and heap analyzer for .NET. It captures standard
managed dumps, finds retained memory, traces GC roots, and can correlate live objects with the call
stacks that allocated them.

# Installation
```bash
dotnet tool install -g sherlock-tools
```

# Usage

```text
# Low-overhead allocation sampling (~100 KiB EventPipe, no native profiler)
sl run --mode sample --snapshot-on +10s -- dotnet run --project MyApp

# Exact allocations + per-object whoalloc correlation on exit
sl run --mode correlate --snapshot-on exit --include-process "MyApp*" -- dotnet run --project MyApp

# Attach to a running .NET process, sample allocations for 15s, and dump
sl collect -p <PID> --sample 15s
```

```text
sl> run --mode correlate -- dotnet run --project MyApp
sl> snapshot
sl[s1]> dominators
sl[s1]> gcroot 0x137e15ac0
sl[s1]> whoalloc 0x137e15ac0
```

<img width="1912" height="1163" alt="screenshot" src="./docs/img/1.png" />
<img width="1912" height="1163" alt="screenshot" src="./docs/img/2.png" />

<div align="center">
    <img src="https://count.getloli.com/get/@mircodz-sherlock-tools?theme=asoul&padding=3" /><br>
</div>
