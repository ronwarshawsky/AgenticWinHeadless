"""Real subprocess tests for BgDesk diagnostics; run after building DiagnosticsFixture."""
import glob
import json
import os
import pathlib
import subprocess
import tempfile

ROOT = pathlib.Path(__file__).resolve().parent
EXE = ROOT / "DiagnosticsFixture" / "bin" / "Debug" / "net10.0-windows" / "DiagnosticsFixture.exe"


def run(mode, directory, limit=10_000_000, retained=7, count=0, env=None):
    return subprocess.Popen([str(EXE), mode, str(directory), str(limit), str(retained), str(count)],
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)


def events(directory):
    entries = []
    for file in glob.glob(str(directory / "bgdesk-*.jsonl")):
        with open(file, encoding="utf-8-sig") as stream:
            entries.extend(json.loads(line) for line in stream if line.strip())
    return entries


def names(records):
    return [record["Properties"]["Event"] for record in records]


with tempfile.TemporaryDirectory(prefix="bgdesk-diagnostics-") as temp:
    root = pathlib.Path(temp)
    concurrent = root / "concurrent"
    processes = [run("write", concurrent, count=400) for _ in range(4)]
    for process in processes:
        out, err = process.communicate(timeout=30)
        assert process.returncode == 0, (out, err)
    records = events(concurrent)
    assert names(records).count("fixture.event") == 1600
    assert len({r["Properties"]["Pid"] for r in records}) == 4
    assert "fixture.debug" not in names(records)

    debug = root / "debug"
    env = os.environ.copy()
    env["BGDESK_LOG_LEVEL"] = "DEBUG"
    process = run("failure", debug, env=env)
    process.communicate(timeout=15)
    records = events(debug)
    assert process.returncode == 0 and "fixture.debug" in names(records)
    assert "fixture.failure" in names(records)
    assert "secret-typed-token" not in json.dumps(records)

    rolling = root / "rolling"
    process = run("write", rolling, limit=4096, retained=3, count=500)
    process.communicate(timeout=20)
    assert process.returncode == 0
    assert 1 < len(list(rolling.glob("bgdesk-*.jsonl"))) <= 3
    assert events(rolling)

    shared_rolling = root / "shared-rolling"
    processes = [run("write", shared_rolling, limit=4096, retained=3, count=400) for _ in range(4)]
    for process in processes:
        out, err = process.communicate(timeout=30)
        assert process.returncode == 0, (out, err)
    assert len(list(shared_rolling.glob("bgdesk-*.jsonl"))) <= 3
    assert events(shared_rolling)  # Every retained record must remain valid JSON during concurrent rolling.

    crash = root / "crash"
    process = run("crash", crash)
    process.communicate(timeout=20)
    assert process.returncode != 0
    records = events(crash)
    assert "process.unhandled" in names(records)
    assert "secret-typed-token" not in json.dumps(records)

    hanging = root / "hang"
    process = run("hang", hanging)
    try:
        try:
            process.communicate(timeout=3)
            raise AssertionError("fixture did not hang")
        except subprocess.TimeoutExpired:
            pass
        assert "fixture.start" in names(events(hanging))
    finally:
        process.kill()
        process.communicate(timeout=10)

    probe = root / "probe"
    process = run("probe", probe)
    out, _ = process.communicate(timeout=10)
    assert process.returncode == 1 and b'"statusProbe":"timed out"' in out
    assert "diagnose.status.timeout" in names(events(probe))

    blocked = root / "not-a-directory"
    blocked.write_text("fixture")
    process = run("write", blocked, count=2)
    out, _ = process.communicate(timeout=15)
    assert process.returncode == 0 and b"completed" in out

print("Diagnostics: concurrent writers, rotation, debug, privacy, crash, hang, and unavailable storage passed")
