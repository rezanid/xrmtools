import argparse
import ctypes
import json
import math
import os
from pathlib import Path
import queue
import statistics
import subprocess
import threading
import time


class ProcessMemory(ctypes.Structure):
    _fields_ = [
        ("cb", ctypes.c_uint32), ("page_fault_count", ctypes.c_uint32),
        ("peak_working_set", ctypes.c_size_t), ("working_set", ctypes.c_size_t),
        ("quota_peak_paged_pool", ctypes.c_size_t), ("quota_paged_pool", ctypes.c_size_t),
        ("quota_peak_nonpaged_pool", ctypes.c_size_t), ("quota_nonpaged_pool", ctypes.c_size_t),
        ("pagefile", ctypes.c_size_t), ("peak_pagefile", ctypes.c_size_t),
        ("private_bytes", ctypes.c_size_t),
    ]


def memory(pid):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    psapi = ctypes.WinDLL("psapi", use_last_error=True)
    kernel.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
    kernel.OpenProcess.restype = ctypes.c_void_p
    kernel.CloseHandle.argtypes = [ctypes.c_void_p]
    psapi.GetProcessMemoryInfo.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32]
    handle = kernel.OpenProcess(0x410, False, pid)
    if not handle:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        counters = ProcessMemory()
        counters.cb = ctypes.sizeof(counters)
        if not psapi.GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb):
            raise ctypes.WinError(ctypes.get_last_error())
        return {"privateBytes": counters.private_bytes, "workingSetBytes": counters.working_set}
    finally:
        kernel.CloseHandle(handle)


def read_response(stream, mode):
    if mode == "backend":
        return json.loads(stream.readline())
    while True:
        headers = {}
        while True:
            line = stream.readline()
            if line in (b"\r\n", b"\n"):
                break
            if not line:
                raise RuntimeError("LSP closed before its response")
            key, value = line.decode("ascii").split(":", 1)
            headers[key.lower()] = value.strip()
        message = json.loads(stream.read(int(headers["content-length"])))
        if message.get("id") == 1:
            return message


def run(payload, mode, home, hook=None, log=None):
    exe = payload / "dotnet" / "dotnet.exe"
    args = {"version": ["--version"], "help": ["sql", "--help"],
            "backend": ["backend", "serve"], "lsp": ["sql", "lsp", "--stdio"]}[mode]
    env = os.environ.copy()
    env["XRMTOOLS_HOME"] = str(home)
    env.pop("DOTNET_STARTUP_HOOKS", None)
    env.pop("XRMTOOLS_G1C_ASSEMBLY_LOG", None)
    if hook:
        env["DOTNET_STARTUP_HOOKS"] = str(hook)
        env["XRMTOOLS_G1C_ASSEMBLY_LOG"] = str(log)
    start = time.perf_counter()
    process = subprocess.Popen([str(exe), str(payload / "xrmtools.dll"), *args],
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, env=env)
    try:
        if mode in ("version", "help"):
            stdout, stderr = process.communicate(timeout=20)
            if process.returncode or not stdout:
                raise RuntimeError(f"{mode} failed: {stderr.decode(errors='replace')}")
            return {"ms": (time.perf_counter() - start) * 1000}
        body = (b'{"id":"11111111-2222-4333-8444-555555555555","operation":"hello","version":2}\n' if mode == "backend" else
                b'{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":null,"capabilities":{}}}')
        if mode == "lsp":
            body = f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body
        process.stdin.write(body)
        process.stdin.flush()
        response_queue = queue.Queue()

        def receive():
            try:
                response_queue.put((read_response(process.stdout, mode), None))
            except Exception as exc:
                response_queue.put((None, exc))

        threading.Thread(target=receive, daemon=True).start()
        response, error = response_queue.get(timeout=20)
        elapsed = (time.perf_counter() - start) * 1000
        if error:
            raise error
        if mode == "backend" and (response.get("kind") != "complete" or response.get("version") != 2):
            raise RuntimeError(f"Unexpected backend response: {response}")
        if mode == "lsp" and "capabilities" not in response.get("result", {}):
            raise RuntimeError(f"Unexpected LSP response: {response}")
        measurement = {"ms": elapsed, **memory(process.pid)}
        process.stdin.close()
        process.stdin = None
        _, stderr = process.communicate(timeout=20)
        if process.returncode or stderr:
            raise RuntimeError(f"{mode} failed: {stderr.decode(errors='replace')}")
        return measurement
    finally:
        if process.poll() is None:
            process.kill()
            process.wait()


def summary(values):
    ordered = sorted(values)
    return {"median": statistics.median(ordered), "p95": ordered[math.ceil(0.95 * len(ordered)) - 1]}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--before", type=Path, required=True)
    parser.add_argument("--after", type=Path, required=True)
    parser.add_argument("--hook", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--samples", type=int, default=30)
    args = parser.parse_args()
    if args.samples < 1:
        parser.error("--samples must be positive")
    args.output.mkdir(parents=True, exist_ok=False)
    paths = {"before": args.before.resolve(), "after": args.after.resolve()}
    results = {}
    for mode in ("version", "help", "backend", "lsp"):
        samples = {key: [] for key in paths}
        for index in range(args.samples):
            for key in (("before", "after") if index % 2 == 0 else ("after", "before")):
                home = args.output / f"{key}-{mode}-home"
                home.mkdir(exist_ok=True)
                samples[key].append(run(paths[key], mode, home))
        results[mode] = {}
        for key in paths:
            log = args.output / f"{key}-{mode}-assemblies.txt"
            run(paths[key], mode, args.output / f"{key}-{mode}-home", args.hook.resolve(), log)
            loaded = log.read_text(encoding="utf-8-sig").splitlines()
            forbidden = [name for name in loaded if name.lower().startswith(
                ("xrmtools.codegeneration", "microsoft.codeanalysis", "microsoft.build", "scriban"))]
            if forbidden:
                raise RuntimeError(f"{key} {mode} loaded generation-only dependencies: {forbidden}")
            result = {"samples": samples[key], "ms": summary([sample["ms"] for sample in samples[key]]),
                      "assemblyCount": len(loaded), "generationAssemblies": forbidden,
                      "instrumentedExitMemory": json.loads(Path(str(log) + ".memory.json").read_text())}
            if mode in ("backend", "lsp"):
                result["privateMiB"] = summary([sample["privateBytes"] / 1048576 for sample in samples[key]])
                result["workingSetMiB"] = summary([sample["workingSetBytes"] / 1048576 for sample in samples[key]])
            results[mode][key] = result
    (args.output / "results.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
    print(json.dumps(results, indent=2))


if __name__ == "__main__":
    main()
