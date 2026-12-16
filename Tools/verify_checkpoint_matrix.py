"""S07: локальная матрица чистого профиля, обновления и отката Windows Player.

  python -B Tools/verify_checkpoint_matrix.py run
  python -B Tools/verify_checkpoint_matrix.py verify Logs/CheckpointMatrix-<token>

Требуется Python 3.10 или новее. Run использует только две сборки из Builds и новые QA-профили под Logs.
Verify не запускает игру и не пишет файлы. Оба режима не трогают живой профиль.
Внутренние прогоны не заменяют чистый ПК, загрузку при отключении питания
или ручную проверку интерфейса. Переключение языка в этой сборке отсутствует.
"""

import argparse
import base64
import binascii
import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path
from uuid import uuid4

# Импорт не создаёт __pycache__ даже при запуске без -B.
sys.dont_write_bytecode = True
from verify_profile import GUID, MASKS, check_path, envelope, read_bytes, receipts, require


ROOT = Path(__file__).resolve().parents[1]
LOGS = ROOT / "Logs"
WORKDIR = "Данные игрока"
BUILDS = {"previous": "WorkshopProfile", "current": "WorkshopCheckpoint"}
VTP, VTS, VTC = "signboard.vtp", "settings.vts", "signboard.vtc"
RECORDS = tuple(n + suffix for n in (VTP, VTS, VTC) for suffix in ("", ".bak"))
MAX_RECORD = 512 * 1024
MAX_LOG = 16 * 1024 * 1024
CHECKPOINT = "VT-WORKSHOP-CHECKPOINT 1"
LEVEL = "level=workshop.signboard:1"
SECTION_MASKS = MASKS[0], MASKS[1] | 1, MASKS[2]


def digest(data):
    return hashlib.sha256(data).hexdigest()


def is_guid(value):
    return isinstance(value, str) and GUID.fullmatch(value) and value != "0" * 32


def need(present, name):
    require(name in present, f"Missing expected file: {name}")
    return present[name]


def write_new(path, data):
    with path.open("xb") as output:
        output.write(data)


def collect(path, names=RECORDS, missing_dir=False):
    try:
        check_path(path, directory=True)
    except FileNotFoundError:
        if missing_dir:
            return {}
        raise
    contents = {}
    for name in names:
        try:
            contents[name] = read_bytes(path / name, MAX_RECORD)
        except FileNotFoundError:
            continue
    return contents


def same_slots(before, after, record_names, step):
    for name in record_names:
        require(before.get(name) == after.get(name), f"{step}: bytes changed in {name}")


def expect_files(files, *names):
    require(files.keys() == set(names), f"Wrong files: got {', '.join(files)}, expected {', '.join(names)}")


def settings(data, expected):
    require(envelope(data, VTS) == [
        "VT-WORKSHOP-SETTINGS 1", "controls=ru-RU keyboard.mouse.v1", "view=" + expected,
    ], "Settings are not the expected v1 values")


def paper(data, count):
    rows = envelope(data, VTP)
    require(len(rows) == 4 + count and rows[:2] == ["VT-WORKSHOP-SIGN 1", LEVEL]
            and rows[3] == f"receipts={count}", "Profile header or receipt count changed")
    ids = rows[4:]
    h = rows[2].removeprefix("best=").split(" ")
    require(len(h) == 7 and rows[2].startswith("best=") and is_guid(h[0]) and h[0] in ids
            and all(is_guid(k) for k in ids) and len(set(ids)) == count
            and re.fullmatch(r"[1-9][0-9]{0,9}", h[1]) and int(h[1]) <= 2147483647
            and h[2] == "07" and re.fullmatch(r"0[0-7]", h[3])
            and all(re.fullmatch(r"[0-9a-f]{16}", m) for m in h[4:]),
            "Invalid best print or duplicate/invalid receipt")
    mask = tuple(int(m, 16) for m in h[4:])
    replacements = int(h[3], 16)
    for i, value in enumerate(mask):
        require(value & ~SECTION_MASKS[i] == 0 and (value == 0) == bool(replacements & (1 << i)),
                f"Invalid original cells in section {i + 1}")
    return h, ids, mask


def checkpoint(data, terminal=False):
    rows = envelope(data, VTC)
    require(len(rows) == 11 and rows[:2] == [CHECKPOINT, LEVEL]
            and rows[3] == "parts=7" and rows[2].startswith("head="), "Unexpected checkpoint schema")
    h = rows[2][5:].split(" ")
    require(len(h) == 6 and is_guid(h[0]) and is_guid(h[1]) and h[0] != h[1]
            and re.fullmatch(r"[1-9][0-9]{0,9}", h[2]) and int(h[2]) <= 2147483647
            and re.fullmatch(r"0[0-9a-f]", h[3])
            and all(re.fullmatch(r"0[0-7]", p) for p in h[4:]), "Invalid checkpoint head")
    flags, seats, replacement = (int(v, 16) for v in h[3:])
    parts = []
    for body, cells in zip(rows[4:], (690, 126, 126, 126, 138, 24, 1782)):
        try:
            data = b"" if body == "-" else base64.b64decode(body, validate=True)
        except binascii.Error as error:
            raise ValueError("Malformed checkpoint part") from error
        require(body == "-" or (len(data) == 2 * cells and base64.b64encode(data).decode("ascii") == body
                                and any(data[::2])), "Wrong checkpoint part length or empty body")
        require(all(m <= 5 and w < 255 and (m != 0 or w == 0)
                    for m, w in zip(data[::2], data[1::2])), "Invalid material or wear")
        parts.append(data)
    require((flags == 8 and seats == 0 and replacement == 0 and not any(parts)) if terminal else flags < 8,
            "Checkpoint terminal marker disagrees with contents")
    return h[0], h[1], int(h[2]), flags, seats, replacement, parts


STEPS = (
    ("01-clean-write", "current", "write", "clean"),
    ("02-clean-resume", "current", "read", "clean"),
    ("03-previous-profile", "previous", "write", "upgrade"),
    ("04-add-checkpoint", "current", "write", "upgrade"),
    ("05-rollback", "previous", "read", "upgrade"),
    ("06-forward-peek", "current", "peek", "upgrade"),
    ("07-forward-peek", "current", "peek", "upgrade"),
    ("08-forward-resume", "current", "read", "upgrade"),
    ("09-stale-receipt", "current", "stale", "stale"),
    ("10-incompatible-level", "current", "incompatible", "incompatible"),
)
GROUPS = ("clean", "upgrade", "stale", "incompatible")
DEFAULTS, CUSTOM = "0.105 72 0 0.6", "0.183 81 1 0.37"


def files_sha(files):
    return {name: digest(data) for name, data in files.items()}


def qa_folder(work, token):
    require(bool(is_guid(token)), "Invalid QA profile token")
    return work / "Logs" / ("ProfileQA-" + token)


def input_run(path):
    path = path.absolute()
    require(path.parent == LOGS and re.fullmatch(r"CheckpointMatrix-[0-9a-f]{32}", path.name)
            and is_guid(path.name.rsplit("-", 1)[1]), "Expected Logs/CheckpointMatrix-<non-zero token>")
    check_path(LOGS, directory=True)
    check_path(path, directory=True)
    return path


def binaries():
    builds = ROOT / "Builds"
    check_path(builds, directory=True)
    records = {}
    for revision, name in BUILDS.items():
        folder = builds / name
        data = folder / "Workshop_Data"
        managed = data / "Managed"
        for directory in (folder, data, managed):
            check_path(directory, directory=True)
        exe = read_bytes(folder / "Workshop.exe", 16 * 1024 * 1024)
        sandbox = read_bytes(managed / "VoxelTear.Sandbox.dll", 16 * 1024 * 1024)
        engine = read_bytes(folder / "UnityPlayer.dll", 256 * 1024 * 1024)
        flag = "-checkpointSmoke" if revision == "current" else "-profileSmoke"
        require(all(image.startswith(b"MZ") for image in (exe, sandbox, engine))
                and flag.encode("utf-16-le") in sandbox, f"{name}: not a Windows Player with {flag}")
        records[revision] = {"exe": digest(exe), "sandbox": digest(sandbox), "unity": digest(engine)}
    require(records["previous"]["sandbox"] != records["current"]["sandbox"], "Builds have the same Sandbox DLL")
    return records



def require_idle():
    """Observe process names without opening or stopping any process."""
    import ctypes
    from ctypes import wintypes as wt

    class Entry(ctypes.Structure):
        _fields_ = [
            ("dwSize", wt.DWORD), ("cntUsage", wt.DWORD), ("pid", wt.DWORD),
            ("heap", ctypes.c_size_t), ("module", wt.DWORD), ("threads", wt.DWORD),
            ("parent", wt.DWORD), ("priority", wt.LONG), ("flags", wt.DWORD),
            ("program", wt.WCHAR * 260),
        ]

    win = ctypes.WinDLL("kernel32", use_last_error=True)
    snapshot = win.CreateToolhelp32Snapshot
    snapshot.argtypes, snapshot.restype = [wt.DWORD, wt.DWORD], wt.HANDLE
    read_one, read_next, close = win.Process32FirstW, win.Process32NextW, win.CloseHandle
    for read in (read_one, read_next):
        read.argtypes, read.restype = [wt.HANDLE, ctypes.POINTER(Entry)], wt.BOOL
    close.argtypes, close.restype = [wt.HANDLE], wt.BOOL
    handle = snapshot(2, 0)  # TH32CS_SNAPPROCESS
    if handle == wt.HANDLE(-1).value:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        entry = Entry()
        entry.dwSize = ctypes.sizeof(entry)
        if not read_one(handle, ctypes.byref(entry)):
            raise ctypes.WinError(ctypes.get_last_error())
        while True:
            name = entry.program.casefold()
            require(name not in ("unity.exe", "workshop.exe"),
                    f"{entry.program} is running (PID {entry.pid}); no test Player started")
            if not read_next(handle, ctypes.byref(entry)):
                if ctypes.get_last_error() != 18:  # ERROR_NO_MORE_FILES
                    raise ctypes.WinError(ctypes.get_last_error())
                break
    finally:
        close(handle)


def launch(revision, mode, work, token, log):
    check_path(work, directory=True)
    check_path(log.parent, directory=True)
    exe = ROOT / "Builds" / BUILDS[revision] / "Workshop.exe"
    check_path(exe)
    require(not os.path.lexists(log), f"Log already exists: {log.name}")
    require_idle()
    flag = "-profileSmoke" if revision == "previous" else "-checkpointSmoke"
    command = [str(exe), "-batchmode", "-force-d3d11", flag, mode, "-profileToken", token, "-logFile", str(log)]
    startup = subprocess.STARTUPINFO()
    startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
    startup.wShowWindow = subprocess.SW_HIDE
    with subprocess.Popen(command, cwd=work, startupinfo=startup, stdin=subprocess.DEVNULL,
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, shell=False) as child:
        try:
            child.wait(timeout=155)
        except (subprocess.TimeoutExpired, KeyboardInterrupt):
            # Только непосредственный дочерний процесс этого прогона, никогда по имени или по чужому PID.
            child.kill()
            child.wait()
            raise
        require(child.returncode == 0, f"{log.name}: Player {child.pid} exited {child.returncode}")
        return child.pid, child.returncode


def events(data, component):
    text = data.decode("utf-8", errors="replace")
    engine = re.findall(r"^Initialize engine version: ([^\r\n]+)", text, re.MULTILINE)
    require(len(engine) == 1 and "Forcing GfxDevice: Direct3D 11" in text,
            "Expected one actual D3D11 Player startup")
    return engine[0], re.findall(r"^\[" + component + r"\] ([^\r\n]+)", text, re.MULTILINE)


def matches(entries, *prefixes):
    require(len(entries) == len(prefixes), f"Unexpected smoke event count: {entries}")
    for actual, prefix in zip(entries, prefixes):
        require(actual == prefix or actual.startswith((prefix + ",", prefix + ";")),
                f"Expected event {prefix!r}, got {actual!r}")


def validate_checkpoint_log(log, mode, key, count, score, wear):
    version, entries = events(log, "CheckpointSmoke")
    expected = mode.upper() + " PASS"
    if mode != "incompatible":
        expected += " attempt=" + key
    if mode == "write":
        expected += f"; seats=5; replacements=4; wear={wear}; receipts={count}"
    elif mode == "read":
        expected += f"; print={score}/101; receipts={count}; terminal"
    elif mode == "peek":
        expected += "; same revision and no new receipt"
    elif mode == "stale":
        expected += "; durable receipt blocked active snapshot"
    elif mode == "incompatible":
        expected += "; protected checkpoint; confirmed profile unaffected"
    matches(entries, expected)
    return version


def next_level(data):
    # Меняется только версия карты; корректный SHA отличает смену карты от битого файла.
    rows = envelope(data, VTC)
    require(rows[:2] == [CHECKPOINT, LEVEL], "Expected a v1 source fixture")
    rows[1] = "level=workshop.signboard:2"
    body = ("\n".join(rows) + "\n").encode("ascii")
    return body + ("sha256=" + digest(body) + "\n").encode("ascii")


def run_matrix():
    require(os.name == "nt", "Player launch is supported on Windows only; use verify elsewhere")
    # Refuse a misplaced or identical candidate before creating any files.
    versions = binaries()
    check_path(LOGS, directory=True)
    directory = LOGS / ("CheckpointMatrix-" + uuid4().hex)
    directory.mkdir()
    work = directory / WORKDIR
    (work / "Logs").mkdir(parents=True)
    tokens = {group: uuid4().hex for group in GROUPS}
    reports, snapshots = {}, {}
    print(f"QA: {directory.relative_to(ROOT)}", flush=True)
    for name, revision, mode, group in STEPS:
        profile = qa_folder(work, tokens[group])
        if group in ("stale", "incompatible"):
            # Seed a new isolated copy, never overwrite an existing QA profile.
            profile.mkdir()
            if group == "stale":
                # Model a process stopping after result commit but before retiring the checkpoint.
                fixture = {**snapshots["08-forward-resume"], VTC: snapshots["04-add-checkpoint"][VTC]}
            else:
                fixture = {**snapshots["04-add-checkpoint"], VTC: next_level(snapshots["04-add-checkpoint"][VTC])}
            for filename, data in fixture.items():
                write_new(profile / filename, data)
        log = work / "Logs" / (name + ".log")
        pid, code = launch(revision, mode, work, tokens[group], log)
        files = collect(profile)
        snapshots[name] = files
        destination = directory / name
        destination.mkdir()
        for filename, data in files.items():
            write_new(destination / filename, data)
        reports[name] = {"pid": pid, "exit": code, "files": files_sha(files),
                         "log": digest(read_bytes(log, MAX_LOG))}
        print(f"{name}: PID {pid}, exit {code}", flush=True)

    require(binaries() == versions, "A tested binary changed during the matrix")
    data = {"format": 1, "builds": versions, "tokens": tokens, "processes": reports}
    write_new(directory / "evidence.json", (json.dumps(data, indent=2) + "\n").encode("utf-8"))
    verify(directory)


def get_evidence(directory):
    data = json.loads(read_bytes(directory / "evidence.json", MAX_RECORD))
    require(isinstance(data, dict) and data.get("format") == 1, "Unknown matrix evidence version")
    builds, tokens, reports = (data.get(name) for name in ("builds", "tokens", "processes"))
    require(all(isinstance(v, dict) for v in (builds, tokens, reports)), "Bad matrix manifest")
    require(tokens.keys() == set(GROUPS) and all(is_guid(v) for v in tokens.values())
            and len(set(tokens.values())) == len(GROUPS), "Expected distinct isolated profile roots")
    require(builds.keys() == BUILDS.keys(), "Expected previous and current build fingerprints")
    for m in builds.values():
        require(isinstance(m, dict) and m.keys() == {"exe", "sandbox", "unity"}
                and all(isinstance(h, str) and re.fullmatch(r"[0-9a-f]{64}", h) for h in m.values()),
                "Invalid build fingerprints")
    require(builds["previous"]["sandbox"] != builds["current"]["sandbox"], "Only one Sandbox build was tested")
    require(reports.keys() == {name for name, *_ in STEPS}, "Missing process evidence")
    work = directory / WORKDIR
    check_path(work, directory=True)
    check_path(work / "Logs", directory=True)

    snapshots, logs = {}, {}
    last = {}
    for name, _, _, group in STEPS:
        report = reports[name]
        require(isinstance(report, dict) and type(report.get("pid")) is int and report["pid"] > 0
                and type(report.get("exit")) is int and report["exit"] == 0, f"{name}: no successful Player exit")
        snapshots[name] = collect(directory / name)
        logs[name] = read_bytes(work / "Logs" / (name + ".log"), MAX_LOG)
        require(report.get("files") == files_sha(snapshots[name]) and report.get("log") == digest(logs[name]),
                f"{name}: snapshot/log checksum mismatch")
        last[group] = snapshots[name]
    for group, files in last.items():
        require(collect(qa_folder(work, tokens[group])) == files, f"{group}: final profile differs from evidence")
    return builds, snapshots, logs


def active_order(data):
    revision, key, attempt, flags, seats, replacements, parts = checkpoint(data)
    require((flags, seats, replacements) == (7, 5, 4) and all(parts[1:4])
            and not any(parts[i] for i in (0, 4, 5, 6)), "Wrong saved stage, tray, gate, seat or replacement")
    require(parts[2][3] > 0 and parts[3][126] == 5, "Probe lost the worn original cell or marked replacement")
    original = tuple(sum(1 << bit for bit, material in enumerate(part[:126:2]) if material == 3)
                     for part in parts[1:4])
    require(original == (SECTION_MASKS[0], SECTION_MASKS[1] & ~1, 0),
            "Probe did not preserve the precise chipped relief and replacement")
    return revision, key, attempt, replacements, original


def retired(files, original_order):
    data = need(files, VTC)
    require(data == need(files, VTC + ".bak"), "Checkpoint must be retired in both slots")
    revision, key, attempt, *_ = checkpoint(data, terminal=True)
    require(revision != original_order[0] and (key, attempt) == original_order[1:3],
            "Retirement must belong to the same restored attempt but a new revision")


def verify(directory):
    directory = input_run(directory)
    builds, s, logs = get_evidence(directory)

    clean, resumed = s["01-clean-write"], s["02-clean-resume"]
    expect_files(clean, VTC)
    expect_files(resumed, VTP, VTC, VTC + ".bak")
    first = active_order(clean[VTC])
    retired(resumed, first)
    best, seen, originals = paper(resumed[VTP], 1)
    require(seen == [first[1]] and best[0] == first[1] and int(best[1]) == first[2]
            and int(best[3], 16) == first[3] and originals == first[4],
            "Fresh resume did not preserve the original cells and replacement in the confirmed paper")
    score = sum(m.bit_count() for m in originals)

    old, added, rollback = s["03-previous-profile"], s["04-add-checkpoint"], s["05-rollback"]
    expect_files(old, VTP, VTS)
    (old_best,) = receipts(old[VTP], 1, VTP)
    settings(old[VTS], CUSTOM)
    expect_files(added, VTP, VTS, VTC)
    same_slots(old, added, (VTP, VTS), "Upgrade")
    active = active_order(added[VTC])
    require(len({first[1], active[1], old_best}) == 3, "Independent routes must have independent attempt keys")
    expect_files(rollback, VTP, VTP + ".bak", VTS, VTS + ".bak", VTC)
    same_slots(added, rollback, (VTC,), "Rollback")
    rolled_keys = receipts(rollback[VTP], 3, VTP)
    require(rolled_keys[:2] == receipts(rollback[VTP + ".bak"], 2, VTP + ".bak") and rolled_keys[0] == old_best
            and rollback[VTS + ".bak"] == old[VTS], "Rollback did not retain the prior result and settings backup")
    settings(rollback[VTS], DEFAULTS)

    for name in ("06-forward-peek", "07-forward-peek"):
        require(s[name] == rollback, f"{name}: simply reopening modified profile bytes")
    finished = s["08-forward-resume"]
    expect_files(finished, *RECORDS)
    retired(finished, active)
    same_slots(rollback, finished, (VTS, VTS + ".bak"), "Forward resume")
    require(finished[VTP + ".bak"] == rollback[VTP]
            and receipts(finished[VTP], 4, VTP) == rolled_keys + [active[1]],
            "Returning to the new build must add exactly the restored attempt and retain the best paper")
    require(s["09-stale-receipt"] == {**finished, VTC: added[VTC]},
            "Already confirmed checkpoint was resumed or edited")
    require(s["10-incompatible-level"] == {**added, VTC: next_level(added[VTC])},
            "An incompatible level changed data or blocked confirmed progress")

    version = {}
    for name, build, mode, group in STEPS:
        if build == "previous":
            build_version, entries = events(logs[name], "ProfileSmoke")
            if mode == "write":
                matches(entries, f"WRITE PASS best={old_best} 100/101; receipts=1")
            else:
                matches(entries, f"REOPEN best={old_best} 100/101", f"READ PASS best={old_best}; receipts=3")
        else:
            point = first if group == "clean" else active
            saved = clean[VTC] if group == "clean" else added[VTC]
            count = (0 if group == "clean" else 1) if mode == "write" else (1 if group == "clean" else 4)
            build_version = validate_checkpoint_log(logs[name], mode, point[1], count, score, checkpoint(saved)[6][2][3])
        require(version.setdefault(build, build_version) == build_version, "Engine version changed within the same build")

    print(f"PASS: {len(STEPS)} отдельных запусков D3D11")
    for build, label in BUILDS.items():
        print(f"  {label}: Unity {version[build]}, VoxelTear.Sandbox.dll sha256={builds[build]['sandbox']}")
    print(f"  Чистый профиль: {score}/101, оригиналы и замена восстановлены, зачёт один.")
    print("  Обновление → откат → возврат: оттиск 100/101 сохранён, контрольная точка открылась дважды.")
    print("  Итоговый профиль: 4 зачёта (3 до возврата + 1), повтор подтверждённой точки заблокирован.")
    print("  Чужая версия карты: снимок защищён, подтверждённый оттиск и настройки на месте.")
    print(f"  signboard.vtp sha256={digest(finished[VTP])}; evidence: {directory.relative_to(ROOT)}")
    print("  Не проверены: чистый ПК, переключение языка, ручной ввод, остановка процесса прямо во время записи и отключение питания.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("run", help="запустить только два известных локальных Player в изоляции")
    reader = commands.add_parser("verify", help="прочитать доказательства без запуска Player или изменений")
    reader.add_argument("matrix", type=Path)
    arguments = parser.parse_args()
    try:
        if arguments.command == "run":
            run_matrix()
        else:
            verify(arguments.matrix)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        parser.exit(1, f"FAIL: {error}\n")
