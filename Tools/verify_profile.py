"""Независимая проверка результата двух запусков ProfilePersistenceSmoke (только чтение).

Из корня проекта, подставив тот же 32-значный token и имена своих логов:
python Tools/verify_profile.py Logs/ProfileQA-<token> Logs/Profile-smoke-write-1.log Logs/Profile-smoke-read-1.log
"""

import argparse
import hashlib
import re
import stat
from pathlib import Path


LOGS = Path(__file__).resolve().parents[1] / "Logs"
GUID = re.compile(r"[0-9a-f]{32}")
# Эталон workshop.signboard:1, слева направо. Не получать эти значения из кода игры.
# «ПЕЧ» — 39 + 32 + 30 штрихов. В первой пробе выбит (0, 0) средней секции.
MASKS = (0x7FC78F1E3C78F1E3, 0x7F060C1BF060C1FF & ~1, 0x63C78F1FEC183060)


def require(ok, message):
    if not ok:
        raise ValueError(message)


def check_path(path, directory=False):
    info = path.lstat()
    linked = getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    regular = stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode) and info.st_nlink == 1
    require(regular and not linked, f"{path.name}: expected an ordinary local QA path")


def read_bytes(path, limit):
    check_path(path)
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    require(0 < len(data) <= limit, f"{path.name}: empty or oversized")
    return data


def envelope(data, name):
    body, marker, footer = data.rpartition(b"sha256=")
    digest = hashlib.sha256(body).hexdigest().encode("ascii")
    require(marker and body.endswith(b"\n") and footer == digest + b"\n", f"{name}: bad SHA-256 or footer")
    return body[:-1].decode("ascii").split("\n")


def receipts(data, count, name):
    lines = envelope(data, name)
    keys = lines[4:]
    require(len(keys) == count and len(set(keys)) == count and
            all(GUID.fullmatch(k) and int(k, 16) for k in keys), f"{name}: invalid attempt receipts")
    masks = " ".join(f"{mask:016x}" for mask in MASKS)
    require(lines[:4] == [
        "VT-WORKSHOP-SIGN 1",
        "level=workshop.signboard:1",
        f"best={keys[0]} 1 07 00 {masks}",
        f"receipts={count}",
    ], f"{name}: wrong schema, best attempt or original cells")
    return keys


def check_log(data, expected, name):
    events = re.findall(rb"\[ProfileSmoke\] ([^\r\n]*)", data)
    require(len(events) == len(expected), f"{name}: missing or unexpected ProfileSmoke events")
    for event, message in zip(events, expected):
        prefix = message.encode("ascii")
        require(event == prefix or event.startswith((prefix + b";", prefix + b",")),
                f"{name}: expected '{message}'")


def verify(folder, write, read):
    # Никогда не ищем сохранения по системе и не переходим по ссылкам из Logs.
    folder, write, read = (p.absolute() for p in (folder, write, read))
    require(folder.parent == LOGS and re.fullmatch(r"ProfileQA-(?!0{32}$)[0-9a-f]{32}", folder.name),
            "Expected Logs/ProfileQA-<non-zero token>")
    require(write != read and all(p.parent == LOGS and re.fullmatch(r"[\w.-]+\.log", p.name)
                                 for p in (write, read)), "Expected two distinct .log files in Logs")
    check_path(LOGS, directory=True)
    check_path(folder, directory=True)
    files = {name: read_bytes(folder / name, 512 * 1024)
             for name in ("signboard.vtp", "signboard.vtp.bak", "settings.vts", "settings.vts.bak")}
    keys = receipts(files["signboard.vtp"], 3, "signboard.vtp")
    previous = receipts(files["signboard.vtp.bak"], 2, "signboard.vtp.bak")
    require(previous == keys[:2], "Profile backup is not the preceding commit")

    for name, view in (("settings.vts", "0.105 72 0 0.6"), ("settings.vts.bak", "0.183 81 1 0.37")):
        require(envelope(files[name], name) == [
            "VT-WORKSHOP-SETTINGS 1", "controls=ru-RU keyboard.mouse.v1", f"view={view}",
        ], f"{name}: wrong schema or settings")

    best = keys[0]
    files[write.name] = read_bytes(write, 16 * 1024 * 1024)
    files[read.name] = read_bytes(read, 16 * 1024 * 1024)
    check_log(files[write.name], [f"WRITE PASS best={best} 100/101; receipts=1"], write.name)
    check_log(files[read.name], [f"REOPEN best={best} 100/101", f"READ PASS best={best}; receipts=3"], read.name)

    print(f"PASS best={best} 100/101; receipts=3; previous=2; settings reset; settings backup intact")
    for name, data in files.items():
        print(hashlib.sha256(data).hexdigest(), name)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("profile_qa", type=Path)
    parser.add_argument("write_log", type=Path)
    parser.add_argument("read_log", type=Path)
    args = parser.parse_args()
    try:
        verify(args.profile_qa, args.write_log, args.read_log)
    except (OSError, ValueError) as error:
        parser.exit(1, f"FAIL: {error}\n")
