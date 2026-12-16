"""Q08: проверка фактического BoundaryQA.tsv и журнала Windows Player.

  python -B Tools/report_boundary_qa.py Logs/Boundary-<token>/BoundaryQA.tsv Logs/Boundary-<token>/Player.log

Только чтение. Длительность перехода до готовности — не время кадра.
Результаты не заменяют замеры FPS, времени кадра CPU/GPU или VRAM.
"""

import argparse
import hashlib
import re
import sys
from dataclasses import dataclass
from decimal import Decimal
from pathlib import Path

sys.dont_write_bytecode = True
from verify_profile import check_path, read_bytes, require


LOGS = Path(__file__).resolve().parents[1] / "Logs"
OBSERVATIONS = (
    "volumes", "voxels", "live_bricks", "live_damage", "macro_used", "macro_extent", "brick_extent",
    "colliders", "collider_parts", "dynamic", "import_owners", "gpu_macro_capacity", "gpu_brick_capacity",
    "gpu_pool_bytes", "gpu_uploaded_bricks", "managed_bytes", "allocated_bytes",
)
HEADER = ("kind", "cycle", "step", "elapsed_ms") + OBSERVATIONS
LIVE = (
    "volumes", "voxels", "live_bricks", "live_damage", "macro_used", "colliders", "collider_parts", "dynamic",
    "import_owners",
)
PEAK = LIVE + ("macro_extent", "brick_extent", "gpu_pool_bytes", "managed_bytes", "allocated_bytes")
CYCLE_STEPS = ("glass", "brick", "reload", "idle")
SHAPE_STEPS = ("sparse-ready", "sparse-cleared", "many-ready", "many-cleared")
ORDER = (
    [("baseline", 0, "idle")]
    + [("cycle", n, step) for n in range(1, 31) for step in CYCLE_STEPS]
    + [("shape", 0, step) for step in SHAPE_STEPS]
)
POSITIVE = re.compile(r"[0-9]{1,19}")
MILLISECONDS = re.compile(r"[0-9]{1,9}(?:\.[0-9]{1,9})?")
MIB = Decimal(1024**2)


@dataclass(frozen=True)
class Observation:
    kind: str
    cycle: int
    step: str
    ms: Decimal
    values: dict

    def __getitem__(self, field):
        return self.values[field]

    @property
    def label(self):
        return f"{self.kind}/{self.cycle}/{self.step}"


def artifact_paths(tsv, player_log):
    tsv, player_log = tsv.absolute(), player_log.absolute()
    require(tsv.name == "BoundaryQA.tsv" and player_log.name == "Player.log"
            and tsv.parent == player_log.parent and tsv.parent.parent == LOGS
            and re.fullmatch(r"Boundary-(?!0{32}$)[0-9a-fA-F]{32}", tsv.parent.name),
            "Use Logs/Boundary-<non-zero token>/BoundaryQA.tsv and its Player.log")
    check_path(LOGS, directory=True)
    check_path(tsv.parent, directory=True)
    return tsv, player_log


def parse_tsv(data):
    lines = data.decode("utf-8-sig").splitlines()
    require(lines and tuple(lines[0].split("\t")) == HEADER, "Unexpected BoundaryQA header or units")
    require(len(lines) == 1 + len(ORDER), f"Expected {len(ORDER)} complete samples, got {len(lines) - 1}")
    records = []
    for lineno, (line, (kind, cycle, step)) in enumerate(zip(lines[1:], ORDER), 2):
        columns = line.split("\t")
        require(len(columns) == len(HEADER)
                and columns[:3] == [kind, str(cycle), step], f"Line {lineno}: unexpected phase/order")
        require(bool(MILLISECONDS.fullmatch(columns[3])), f"Line {lineno}: invalid transition milliseconds")
        require(all(POSITIVE.fullmatch(n) for n in columns[4:]), f"Line {lineno}: invalid nonnegative counter")
        values = {name: int(v) for name, v in zip(OBSERVATIONS, columns[4:])}
        require(all(n < 2**63 for n in values.values()), f"Line {lineno}: counter outside signed Int64")
        records.append(Observation(kind, cycle, step, Decimal(columns[3]), values))
    return records


def player_identity(data):
    text = data.decode("utf-8-sig", errors="replace")
    engine = re.findall(r"^Initialize engine version: ([^\r\n]+)", text, re.MULTILINE)
    renderer = re.findall(r"^\s+Renderer: ([^\r\n]+)", text, re.MULTILINE)
    driver = re.findall(r"^\s+Driver: ([^\r\n]+)", text, re.MULTILINE)
    messages = re.findall(r"^\[BoundaryQA\] ([^\r\n]+)", text, re.MULTILINE)
    require(len(engine) == 1 and len(renderer) == 1 and "Forcing GfxDevice: Direct3D 11" in text
            and re.search(r"^\s+Version:\s+Direct3D 11\.0\b", text, re.MULTILINE)
            and "NullGfxDevice" not in text, "Expected one Windows Player startup with a real D3D11 device")
    meta = [m for line in messages if (m := re.fullmatch(
        r"META v=1 Unity=([^;]+); CPU=([^;]+); GPU=([^;]+); API=([^;]+); buffer=([0-9]+x[0-9]+); "
        r"batch diagnostic; transition milliseconds, not rendered-frame timing\.", line))]
    passed = [line for line in messages if re.match(r"PASS(?:[\s.;]|$)", line)]
    require(len(passed) == 1 and passed[0] == (
        "PASS cycles=30; A/B/A, 30 new chips removed on reset; "
        "sparse=240x112x48/128 occupied, many=96 dynamic+static floor; live state returned."
    ) and not any(line.upper().startswith("FAIL") for line in messages),
            "The paired Player log has no unambiguous BoundaryQA PASS")
    require(len(meta) == 1, "Missing or ambiguous capture metadata")
    unity, cpu, gpu, api, buffer = meta[0].groups()
    require(engine[0].startswith(unity + " ") and api.startswith("Direct3D 11.0")
            and (renderer[0] == gpu or renderer[0].startswith(gpu + " (")),
            "Capture metadata disagrees with standalone D3D11 initialization")
    return engine[0], cpu, gpu, driver[0] if len(driver) == 1 else "неизвестен", buffer


def same_live(baseline, sample):
    differences = [f"{field} {baseline[field]}→{sample[field]}" for field in LIVE
                   if baseline[field] != sample[field]]
    require(not differences, f"{sample.label}: live resources changed: {', '.join(differences)}")


def validate(records):
    baseline, *tail = records
    require(baseline["volumes"] == 14 and baseline["import_owners"] == 0 and baseline["voxels"] > 0,
            "Baseline is not the independent free workshop")
    previous = None
    room_start = {}
    for sample in records:
        require(sample["live_damage"] <= sample["live_bricks"] <= sample["brick_extent"] <= sample["gpu_brick_capacity"]
                and sample["macro_used"] <= sample["macro_extent"] <= sample["gpu_macro_capacity"],
                f"{sample.label}: live arena disagrees with reserved capacities")
        require(sample["voxels"] <= 512 * sample["live_bricks"] and sample["collider_parts"] >= sample["colliders"],
                f"{sample.label}: impossible voxel or collider accounting")
        # VoxelGpuPoolManager.PoolBytes: uint per macro slot, 836 per brick,
        # 256×16-byte palette. Not staging buffers, temp peaks or actual device VRAM.
        expected = 4 * sample["gpu_macro_capacity"] + 836 * sample["gpu_brick_capacity"] + 4096
        require(sample["gpu_pool_bytes"] == expected, f"{sample.label}: wrong GPU pool payload")
        if previous is not None:
            for field in ("gpu_uploaded_bricks", "gpu_macro_capacity", "gpu_brick_capacity"):
                require(sample[field] >= previous[field], f"{sample.label}: {field} went backwards in the same world")
        previous = sample
        if sample.kind != "cycle":
            continue
        if sample.step == "idle":
            same_live(baseline, sample)
            continue
        room = "glass" if sample.step == "reload" else sample.step
        owners = 9 if room == "glass" else 10
        require(sample["import_owners"] == owners and sample["volumes"] == baseline["volumes"] + owners,
                f"{sample.label}: authored placements and runtime volumes disagree")
        same_live(room_start.setdefault(room, sample), sample)

    sparse, sparse_clean, many, many_clean = tail[-4:]
    same_live(baseline, sparse_clean)
    same_live(baseline, many_clean)
    # Sparse: 240×112×48 with 128 separate occupied bricks.
    # Many: 96 dynamic 4×4×4 bodies and one static 64×2×48 floor.
    for sample, expected in (
        (sparse, {"volumes": 1, "voxels": 128, "live_bricks": 128, "macro_used": 2520, "dynamic": 0, "colliders": 1}),
        (many, {"volumes": 97, "voxels": 12288, "live_bricks": 144, "macro_used": 144, "dynamic": 96, "colliders": 97}),
    ):
        for field, delta in expected.items():
            require(sample[field] - baseline[field] == delta, f"{sample.label}: unexpected {field} delta; expected {delta}")
        require(sample["import_owners"] == baseline["import_owners"] and sample["colliders"] > baseline["colliders"],
                f"{sample.label}: missing real physics or an unrelated imported owner")


def rank(values, percentile):
    # Nearest-rank over raw transition durations, including slow first cycle.
    ordered = sorted(values)
    return ordered[(len(ordered) * percentile + 99) // 100 - 1]


def mib(amount):
    return f"{Decimal(amount) / MIB:.2f}"


def report(tsv_data, log_data):
    records = parse_tsv(tsv_data)
    unity, cpu, gpu, driver, buffer = player_identity(log_data)
    validate(records)
    print("PASS: 30 циклов Glass → Brick → Glass → полигон и две контрольные нагрузки.")
    print(f"  Unity {unity} | CPU {cpu} | D3D11 {gpu} | драйвер {driver} | batch-буфер {buffer}")
    print("Время перехода до готовности, мс; nearest-rank, n=30 (не кадровый замер):")
    for step in CYCLE_STEPS:
        samples = [r for r in records if r.kind == "cycle" and r.step == step]
        times = [r.ms for r in samples]
        slowest = max(samples, key=lambda r: r.ms)
        print(f"  {step:6} P50 {rank(times, 50):.3f} | P95 {rank(times, 95):.3f} | "
              f"P99 {rank(times, 99):.3f} | max {slowest.ms:.3f} (цикл {slowest.cycle})")

    baseline = records[0]
    peak = {k: max(v[k] for v in records) for k in PEAK}
    print("Изменение относительно свободного полигона:")
    print("  Редкая сетка 240×112×48: 128 занятых ячеек; второй тест: 96 подвижных тел с отдельным полом.")
    for sample in records[-4:]:
        change = " ".join(f"{field}={sample[field] - baseline[field]:+d}"
                          for field in ("volumes", "voxels", "live_bricks", "macro_used", "collider_parts"))
        print(f"  {sample.step:15} {sample.ms:.3f} мс | {change}")
    print(f"Максимумы среди {len(records)} снимков: {peak['volumes']} объёмов, {peak['voxels']} занятых ячеек, "
          f"{peak['live_bricks']} живых бриков, {peak['collider_parts']} частей коллайдеров, {peak['dynamic']} подвижных тел.")
    print(f"  Арена: {peak['live_damage']} живых буферов урона, {peak['macro_used']} занятых макрослотов, "
          f"адресный диапазон до {peak['macro_extent']} макрослотов / {peak['brick_extent']} бриков.")
    print(f"  GPU: резерв полезных буферов {mib(baseline['gpu_pool_bytes'])} → до {mib(peak['gpu_pool_bytes'])} МиБ; "
          f"{records[-1]['gpu_uploaded_bricks'] - baseline['gpu_uploaded_bricks']} передач бриков после базы; не VRAM.")
    settled = {r.cycle: r for r in records if r.kind == "cycle" and r.step == "idle"}
    print("Покой после циклов 5 / 15 / 30, снимки Unity Profiler (не полный RAM и не пик между снимками):")
    for field in ("managed_bytes", "allocated_bytes"):
        checkpoints = [settled[n][field] for n in (5, 15, 30)]
        if not all(checkpoints):
            print(f"  {field}: недоступно или неполные данные")
            continue
        growth = Decimal(100) * (checkpoints[-1] - checkpoints[0]) / checkpoints[0]
        note = " (>5%: проверить снимки памяти)" if field == "allocated_bytes" and growth > 5 else ""
        print(f"  {field}: {' / '.join(mib(value) for value in checkpoints)} МиБ ({growth:+.2f}% от 5 к 30){note}")
    print("Время кадра CPU/GPU, FPS, экранная плавность и VRAM: не измерялись.")
    print(f"SHA-256 TSV {hashlib.sha256(tsv_data).hexdigest()} | Player log {hashlib.sha256(log_data).hexdigest()}")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    cli.add_argument("table", type=Path)
    cli.add_argument("player_log", type=Path)
    args = cli.parse_args()
    try:
        table, log = artifact_paths(args.table, args.player_log)
        report(read_bytes(table, 512 * 1024), read_bytes(log, 16 * 1024 * 1024))
    except (OSError, ValueError) as error:
        cli.exit(1, f"FAIL: {error}\n")
