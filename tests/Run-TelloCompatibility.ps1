[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('API', 'Vision', 'Extended', 'EDU', 'EDUCurve', 'Collision', 'Metrics')][string]$Suite)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$python = @('python/python.exe', '.runtime/Python314/python.exe', '.venv/Scripts/python.exe') |
    ForEach-Object { Join-Path $repository $_ } |
    Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
    Select-Object -First 1
if (-not $python) { throw 'Simulator Python is missing. Run setup.ps1 from the repository root.' }
$take = New-Item -ItemType Directory -Force -Path (Join-Path (Join-Path $repository '.cache/tello-compatibility') (
    "$Suite-$(Get-Date -Format yyyyMMdd-HHmmss)-$([guid]::NewGuid().ToString('N').Substring(0, 6))"))
$previousLocation = Get-Location
$savedTemp = $env:TEMP
$savedTmp = $env:TMP
$savedData = $env:MANEUVER_STUDIO_DATA
$savedPadProfile = $env:MANEUVER_STUDIO_TELLO_EDU_PADS
try {
    Set-Location -LiteralPath $repository
    $env:MANEUVER_STUDIO_DATA = $env:TEMP = $env:TMP = $take.FullName
    $env:MANEUVER_STUDIO_TELLO_EDU_PADS = $null
    $script = Join-Path $PSScriptRoot "tello_compatibility_$($Suite.ToLowerInvariant()).py"
    $course = Join-Path $PSScriptRoot 'tello_compatibility_course.json'
    @'
import json
import mmap
from pathlib import Path
import re
import struct
import subprocess
import sys
import time

take, script, course = map(Path, sys.argv[1:])
observer = f"tello_observer_{take.name}"
args = [sys.executable, "-B", "-X", "utf8", "studio_worker.py",
        "--robot-model", "ryze_tello", "--tello-sdk", str(script), "--tello-video",
        "--forward-map", f"studio_tello_compatibility_{take.name}",
        "--record", str(take / "record")]
if script.stem.endswith("_vision"):
    args += ["--course-json", course.read_text(encoding="utf-8")]
if script.stem.endswith(("_edu", "_educurve")):
    args += ["--tello-edu-pads", str(course.with_name("tello_compatibility_pads.json"))]
if script.stem.endswith("_collision"):
    args += ["--course-json", json.dumps([{"kind": "obstacle", "x": .26, "y": .26, "z": 1.79}])]
measure_observer = script.stem.endswith(("_extended", "_metrics"))
if measure_observer:
    args += ["--overview-map", observer, "--preview-size", "1920", "1080"]

def observer_sample():
    # Read the producer's publication counter, not a render callback counter.
    slot_bytes = 168 + 4096 * 1080 * 4
    with mmap.mmap(-1, 24 + 3 * slot_bytes, tagname=observer) as mapping:
        deadline = time.monotonic() + 10
        samples = []
        while time.monotonic() < deadline:
            slot, = struct.unpack_from("<i", mapping)
            if 1 <= slot <= 3:
                seq, width, height = struct.unpack_from("<iii", mapping, 24 + (slot - 1) * slot_bytes)
                now = time.monotonic()
                if seq and (not samples or seq > samples[-1][1]):
                    samples.append((now, seq))
                    if now - samples[0][0] >= 5:
                        elapsed = now - samples[0][0]
                        print(f"METRIC observer published {(seq - samples[0][1])/elapsed:.2f} FPS; "
                              f"reader observed {(len(samples)-1)/elapsed:.2f} FPS at {width}x{height}", flush=True)
                        return
            time.sleep(.007)
    raise RuntimeError("No complete observer measurement window")

with (take / "log.txt").open("wb") as log:
    with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=log) as worker:
        try:
            if measure_observer:
                observer_sample()
            code = worker.wait(timeout=100)
        except subprocess.TimeoutExpired:
            try:
                worker.stdin.write(b'{"stop":true}\n')
                worker.stdin.flush()
                worker.wait(timeout=12)
            except (BrokenPipeError, subprocess.TimeoutExpired):
                if worker.poll() is None:
                    subprocess.run(["taskkill.exe", "/PID", str(worker.pid), "/T", "/F"], check=False)
            code = 124
print(take)
log_text = (take / "log.txt").read_text(encoding="utf-8", errors="replace")
print(log_text)
if code == 0 and script.stem.endswith("_vision"):
    match = re.search(r"range 720p=([\d.]+) m 480p=([\d.]+) m", log_text)
    # Independent check against the fixture, never passed to the controller.
    reference = json.loads(course.read_text(encoding="utf-8"))[0]["x"] - .045 - .004 - .03705
    assert match and all(abs(float(measured) - reference) < .08 for measured in match.groups())
    with (take / "record/telemetry.jsonl").open(encoding="utf-8") as telemetry:
        for line in telemetry:
            last = json.loads(line)
    assert last["race"]["gates_passed"] == 1 and last["race"]["collisions"] == 0, last["race"]
    assert last["landing_state"] == "Landed", last["landing_state"]
    print("PASS simulator scorer: target gate passed, no collisions, landed")
if code == 0 and script.stem.endswith("_metrics"):
    with (take / "record/telemetry.jsonl").open(encoding="utf-8") as telemetry:
        assert any(row["landing_state"] == "Landed" and row["altitude_m"] < .05
                   and any(any(step["rotor_ctrl"]) for step in row["physics_steps"])
                   for row in map(json.loads, telemetry))
    print("PASS actual grounded rotor idle without lift")
sys.exit(code)
'@ | & $python -B - $take.FullName $script $course
    if ($LASTEXITCODE) { throw "SDK compatibility suite failed. See $take/log.txt" }
}
finally {
    $env:TEMP = $savedTemp
    $env:TMP = $savedTmp
    $env:MANEUVER_STUDIO_DATA = $savedData
    $env:MANEUVER_STUDIO_TELLO_EDU_PADS = $savedPadProfile
    Set-Location -LiteralPath $previousLocation
}
