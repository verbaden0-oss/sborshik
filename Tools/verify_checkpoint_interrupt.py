"""S07: остановка тестового процесса после Flush(true), перед заменой снимка.

  python -B Tools/verify_checkpoint_interrupt.py run Logs/CheckpointMatrix-<token>
  python -B Tools/verify_checkpoint_interrupt.py verify Logs/CheckpointInterrupt-<token>

Только изолированный профиль и три известные локальные Windows-сборки.
Остановка относится только к созданному дочернему процессу и не имитирует
отключение питания. Существующие сборки и результаты матрицы не меняются.
"""

import argparse
import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path
from uuid import uuid4

sys.dont_write_bytecode = True
import verify_checkpoint_matrix as m


FAULT = "WorkshopCheckpointFault"
PHASE = "TempFlushed"
READY = "interrupt.ready"
STAGES = (
    ("01-previous-write", "previous", "write"),
    ("02-previous-read", "previous", "read"),
    ("03-stable-checkpoint", "current", "write"),
    ("04-fault-resave", "fault", "resave"),
    ("05-interrupted", "fault", "interrupt"),
    ("06-stable-reopen", "current", "peek"),
)


def fault_binary():
    builds = m.ROOT / "Builds"
    root = builds / FAULT
    data = root / "Workshop_Data"
    managed = data / "Managed"
    for path in (builds, root, data, managed):
        m.check_path(path, directory=True)
    exe = root / "Workshop.exe"
    images = {
        "exe": m.read_bytes(exe, 16 * 1024 * 1024),
        "sandbox": m.read_bytes(managed / "VoxelTear.Sandbox.dll", 16 * 1024 * 1024),
        "unity": m.read_bytes(root / "UnityPlayer.dll", 256 * 1024 * 1024),
    }
    m.require(all(pe.startswith(b"MZ") for pe in images.values())
              and READY.encode("utf-16-le") in images["sandbox"], "Missing fault-only Windows diagnostic build")
    return exe, m.files_sha(images)


def marker(token, pid):
    return f"VT-CHECKPOINT-INTERRUPT 1\nnonce={token}\npid={pid}\nphase={PHASE}\n".encode("ascii")


def ensure_owned_live_image(child, exe, argv):
    """Use the open Popen handle, never re-open an unrelated process by PID."""
    import ctypes
    from ctypes import wintypes as wt

    m.require(child.poll() is None and child.args == argv, "Diagnostic child/arguments no longer match")
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    pid_of = kernel.GetProcessId
    pid_of.argtypes, pid_of.restype = [wt.HANDLE], wt.DWORD
    query = kernel.QueryFullProcessImageNameW
    query.argtypes, query.restype = [wt.HANDLE, wt.DWORD, wt.LPWSTR, ctypes.POINTER(wt.DWORD)], wt.BOOL
    handle = int(child._handle)
    m.require(pid_of(handle) == child.pid, "Popen process identity changed")
    image = ctypes.create_unicode_buffer(32768)
    size = wt.DWORD(len(image))
    if not query(handle, 0, image, ctypes.byref(size)):
        raise ctypes.WinError(ctypes.get_last_error())
    m.require(Path(image.value) == exe and child.poll() is None, "Diagnostic executable identity changed")


def stop_at_marker(child, exe, argv, profile, token):
    path = profile / READY
    expected = marker(token, child.pid)
    until = time.monotonic() + 110
    while time.monotonic() < until:
        m.require(child.poll() is None, f"Fault process exited before reaching {PHASE}")
        try:
            m.check_path(path)
            with path.open("rb") as stream:
                data = stream.read(1025)
        except (FileNotFoundError, PermissionError):
            time.sleep(0.05)
            continue
        if data == expected:
            ensure_owned_live_image(child, exe, argv)
            child.kill()
            code = child.wait(timeout=20)
            m.require(code != 0, "The child exited normally instead of being interrupted")
            return child.pid, code
        m.require(expected.startswith(data), "Invalid readiness marker; process not stopped")
        time.sleep(0.05)
    raise ValueError(f"No confirmed {PHASE} marker; process not stopped")


def launch_fault(exe, mode, work, token, log):
    m.require(mode in ("resave", "interrupt") and exe == m.ROOT / "Builds" / FAULT / "Workshop.exe",
              "Invalid fault-only diagnostic command")
    profile = m.qa_folder(work, token)
    for path in (work, work / "Logs", profile):
        m.check_path(path, directory=True)
    m.check_path(exe)
    m.require(not os.path.lexists(log) and not os.path.lexists(profile / READY), "Fault proof path already exists")
    m.require_idle()
    argv = [str(exe), "-batchmode", "-force-d3d11", "-checkpointSmoke", mode, "-profileToken", token,
            "-logFile", str(log)]
    startup = subprocess.STARTUPINFO()
    startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
    startup.wShowWindow = subprocess.SW_HIDE
    child = subprocess.Popen(argv, cwd=work, startupinfo=startup, stdin=subprocess.DEVNULL,
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, shell=False)
    if mode == "resave":
        code = child.wait(timeout=155)
        m.require(code == 0, f"{log.name}: fault resave exited {code}")
        return child.pid, code

    try:
        return stop_at_marker(child, exe, argv, profile, token)
    except BaseException:
        # No validated marker, no deliberate interruption. Fault Player's own timeout releases it.
        try:
            child.wait(timeout=155)
        except subprocess.TimeoutExpired as error:
            raise ValueError(f"Owned diagnostic Player {child.pid} did not exit within its timeout") from error
        raise


def scratch_file(profile):
    m.check_path(profile, directory=True)
    names = [p.name for p in profile.iterdir() if re.fullmatch(r"signboard\.vtc\.tmp-[0-9a-f]{32}", p.name)]
    m.require(len(names) == 1 and m.is_guid(names[0].rsplit("-", 1)[1]), "Expected exactly one owned staged file")
    return names[0], m.read_bytes(profile / names[0], m.MAX_RECORD)


def proof_root(path):
    path = path.absolute()
    m.require(path.parent == m.LOGS and re.fullmatch(r"CheckpointInterrupt-[0-9a-f]{32}", path.name)
              and m.is_guid(path.name.rsplit("-", 1)[1]), "Expected Logs/CheckpointInterrupt-<non-zero token>")
    m.check_path(m.LOGS, directory=True)
    m.check_path(path, directory=True)
    return path


def run(matrix):
    m.require(os.name == "nt", "Player launch is available only on Windows")
    m.require_idle()
    matrix = m.input_run(matrix)
    m.verify(matrix)
    tested, _, _ = m.get_evidence(matrix)
    m.require(m.binaries() == tested, "Previous/current build no longer matches the verified matrix")
    exe, fault = fault_binary()
    m.require(fault["sandbox"] not in {e["sandbox"] for e in tested.values()}, "Fault and stable builds are identical")
    directory = m.LOGS / ("CheckpointInterrupt-" + uuid4().hex)
    directory.mkdir()
    work = directory / m.WORKDIR
    (work / "Logs").mkdir(parents=True)
    token = uuid4().hex
    profile = m.qa_folder(work, token)
    data = {"format": 1, "nonce": token, "matrix": matrix.name, "builds": {**tested, "fault": fault}, "stages": {}}
    print(f"QA: {directory.relative_to(m.ROOT)}", flush=True)
    for name, binary, mode in STAGES:
        log = work / "Logs" / (name + ".log")
        pid, status = (launch_fault(exe, mode, work, token, log) if binary == "fault"
                       else m.launch(binary, mode, work, token, log))
        files = m.collect(profile)
        files_extra = {}
        if name.startswith(("05-", "06-")):
            orphan, scratch = scratch_file(profile)
            files_extra = {orphan: scratch, READY: m.read_bytes(profile / READY, 1024)}
        snapshot = directory / name
        snapshot.mkdir()
        for key, value in {**files, **files_extra}.items():
            m.write_new(snapshot / key, value)
        data["stages"][name] = {"pid": pid, "exit": status, "records": m.files_sha(files),
                                "staged": m.files_sha(files_extra), "log": m.digest(m.read_bytes(log, m.MAX_LOG))}
        action = f", exact {PHASE} marker, owned process interrupted" if mode == "interrupt" else ""
        print(f"{name}: PID {pid}, exit {status}{action}", flush=True)

    m.require(m.binaries() == tested and fault_binary() == (exe, fault), "A binary changed during the test")
    m.write_new(directory / "evidence.json", (json.dumps(data, indent=2) + "\n").encode())
    verify(directory)


def verify(directory):
    directory = proof_root(directory)
    manifest = json.loads(m.read_bytes(directory / "evidence.json", m.MAX_RECORD))
    m.require(isinstance(manifest, dict) and manifest.get("format") == 1, "Invalid interruption manifest")
    token, builds, records = (manifest.get(n) for n in ("nonce", "builds", "stages"))
    m.require(m.is_guid(token) and isinstance(builds, dict) and builds.keys() == {"previous", "current", "fault"}
              and isinstance(records, dict) and records.keys() == {n for n, *_ in STAGES},
              "Incomplete proof metadata")
    for hashes in builds.values():
        m.require(isinstance(hashes, dict) and hashes.keys() == {"exe", "sandbox", "unity"}
                  and all(isinstance(h, str) and re.fullmatch(r"[0-9a-f]{64}", h) for h in hashes.values()),
                  "Invalid build fingerprint")
    m.require(len({d["sandbox"] for d in builds.values()}) == 3, "Three distinct Sandbox binaries expected")

    work = directory / m.WORKDIR
    for path in (work, work / "Logs"):
        m.check_path(path, directory=True)
    states, logs, staged, version = {}, {}, {}, {}
    for name, binary, mode in STAGES:
        status = records[name]
        m.require(isinstance(status, dict) and type(status.get("pid")) is int and status["pid"] > 0
                  and type(status.get("exit")) is int and ((status["exit"] != 0) == (mode == "interrupt")),
                  f"{name}: unexpected exit status")
        snapshot = directory / name
        state = m.collect(snapshot)
        log = m.read_bytes(work / "Logs" / (name + ".log"), m.MAX_LOG)
        extra = {}
        if mode in ("interrupt", "peek"):
            orphan, contents = scratch_file(snapshot)
            extra = {orphan: contents, READY: m.read_bytes(snapshot / READY, 1024)}
        m.require(status.get("records") == m.files_sha(state) and status.get("staged") == m.files_sha(extra)
                  and status.get("log") == m.digest(log), f"{name}: recorded checksums disagree")
        states[mode if binary != "previous" else binary + "-" + mode] = state
        version[name], logs[mode if binary != "previous" else binary + "-" + mode] = m.events(
            log, "ProfileSmoke" if binary == "previous" else "CheckpointSmoke")
        staged[mode] = extra
    m.require(len(set(version.values())) == 1, "Player engine changed across the interruption check")

    old, prior = states["previous-write"], states["previous-read"]
    m.expect_files(old, m.VTP, m.VTS)
    m.expect_files(prior, m.VTP, m.VTP + ".bak", m.VTS, m.VTS + ".bak")
    (best,) = m.receipts(old[m.VTP], 1, m.VTP)
    keys = m.receipts(prior[m.VTP], 3, m.VTP)
    m.require(keys[0] == best and keys[:2] == m.receipts(prior[m.VTP + ".bak"], 2, m.VTP + ".bak")
              and prior[m.VTS + ".bak"] == old[m.VTS], "Old print or settings backup lost")
    m.settings(old[m.VTS], m.CUSTOM)
    m.settings(prior[m.VTS], m.DEFAULTS)
    m.matches(logs["previous-write"], f"WRITE PASS best={best} 100/101; receipts=1")
    m.matches(logs["previous-read"], f"REOPEN best={best} 100/101", f"READ PASS best={best}; receipts=3")

    written, resaved = states["write"], states["resave"]
    point = m.active_order(m.need(written, m.VTC))
    current = m.active_order(m.need(resaved, m.VTC))
    m.require(written == {**prior, m.VTC: written[m.VTC]}
              and resaved == {**prior, m.VTC: resaved[m.VTC], m.VTC + ".bak": written[m.VTC]}
              and current[0] != point[0] and current[1:] == point[1:], "Resave did not create real working copies")
    original = m.checkpoint(resaved[m.VTC])
    m.matches(logs["write"], f"WRITE PASS attempt={point[1]}; seats=5; replacements=4; wear={original[6][2][3]}; receipts=3")
    m.matches(logs["resave"], f"RESAVE PASS attempt={point[1]}; new revision; active backup")

    m.require(resaved == states["interrupt"] == states["peek"], "A canonical or backup byte was modified by interruption")
    extra = staged["interrupt"]
    m.require(extra == staged["peek"], "Reopen changed the abandoned staging file")
    m.require(extra[READY] == marker(token, records["05-interrupted"]["pid"]), "Readiness marker or owned PID mismatch")
    m.require(not any(re.search(r"\bPASS\b", line) for line in logs["interrupt"]), "Interrupted run reported success")
    (orphan,) = [k for k in extra if k != READY]
    scratch = m.checkpoint(extra[orphan])
    m.require(scratch[0] not in (point[0], current[0]) and scratch[1:4] == original[1:4]
              and scratch[4] == 7 and scratch[5:] == original[5:],
              "Flushed scratch is not a new, fully seated revision of the same original attempt")
    m.matches(logs["peek"], f"PEEK PASS attempt={current[1]}; same revision and no new receipt")

    profile = m.qa_folder(work, token)
    name, contents = scratch_file(profile)
    m.require(m.collect(profile) == states["peek"] and name == orphan and contents == extra[orphan]
              and m.read_bytes(profile / READY, 1024) == extra[READY], "Final QA fixture differs from proof")
    print(f"PASS: Windows Player PID {records['05-interrupted']['pid']} остановлен на {PHASE}, до замены файла.")
    print("  Шесть основных и резервных файлов побайтно сохранены. Готовый временный снимок проигнорирован.")
    print("  Отдельный запуск восстановил прежний снимок с 2 установленными секциями, без нового зачёта.")
    print(f"  D3D11 / Unity {next(iter(version.values()))}, fault Sandbox DLL sha256={builds['fault']['sandbox']}")
    print(f"  Временный файл sha256={m.digest(contents)}; evidence: {directory.relative_to(m.ROOT)}")
    print("  Не проверялось отключение питания или восстановление файлов повреждённого диска.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("run", help="прервать строго собственный диагностический Player в QA-профиле").add_argument(
        "matrix", type=Path)
    commands.add_parser("verify", help="проверить сохранённые доказательства без запуска игры").add_argument(
        "proof", type=Path)
    arguments = parser.parse_args()
    try:
        if arguments.command == "run":
            run(arguments.matrix)
        else:
            verify(arguments.proof)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"FAIL: {error}\n")
