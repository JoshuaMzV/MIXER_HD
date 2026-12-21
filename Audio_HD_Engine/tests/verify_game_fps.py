"""Compara múltiples capturas intercaladas de PresentMon del mismo juego y recorrido."""

import argparse
import csv
import math
from pathlib import Path
import statistics


def detect_columns(fieldnames):
    fields = set(fieldnames or [])
    app_col = "Application" if "Application" in fields else None
    pid_col = "ProcessID" if "ProcessID" in fields else ("ProcessId" if "ProcessId" in fields else None)
    swap_col = "SwapChainAddress" if "SwapChainAddress" in fields else None
    period_col = (
        "MsBetweenPresents"
        if "MsBetweenPresents" in fields
        else ("FrameTime" if "FrameTime" in fields else None)
    )
    missing = [
        name
        for name, col in [
            ("Application", app_col),
            ("ProcessID/ProcessId", pid_col),
            ("SwapChainAddress", swap_col),
            ("MsBetweenPresents/FrameTime", period_col),
        ]
        if col is None
    ]
    if missing:
        raise ValueError(
            f"Columnas incompatibles con PresentMon (faltan: {', '.join(missing)}; encontradas: {sorted(fields)})"
        )
    return app_col, pid_col, swap_col, period_col


def fps_metrics(path: Path):
    with path.open(newline="", encoding="utf-8-sig") as file:
        rows = csv.DictReader(file)
        app_col, pid_col, swap_col, period_col = detect_columns(rows.fieldnames)
        source = set()
        periods = []
        for row in rows:
            try:
                period = float(row[period_col])
            except (ValueError, TypeError):
                continue
            if math.isfinite(period) and period > 0:
                periods.append(period)
                source.add((row[app_col].casefold(), row[pid_col], row[swap_col]))
    if len(source) != 1 or not periods:
        raise ValueError(f"{path}: conserva exactamente un proceso y una cadena de presentación del juego.")
    avg_fps = 1000.0 * len(periods) / sum(periods)
    slowest_count = max(1, len(periods) // 100)
    slowest = sorted(periods, reverse=True)[:slowest_count]
    one_percent_low = 1000.0 / (sum(slowest) / len(slowest))
    return next(iter(source))[0], avg_fps, one_percent_low, period_col


def check_interleaved(directo_paths, motor_paths):
    tagged = [(p.stat().st_mtime_ns, "directo", p) for p in directo_paths] + [
        (p.stat().st_mtime_ns, "motor", p) for p in motor_paths
    ]
    tagged.sort(key=lambda item: item[0])
    for i in range(1, len(tagged)):
        if tagged[i][0] == tagged[i - 1][0]:
            raise ValueError("Las capturas deben tener marcas de tiempo distintas para validar el intercalado.")
        if tagged[i][1] == tagged[i - 1][1]:
            raise ValueError(
                "Las capturas no están intercaladas (sin, con, sin, con, ...): "
                + " -> ".join(f"{kind}({p.name})" for _, kind, p in tagged)
            )


def flatten(groups):
    return [Path(p) for group in groups for p in group]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--directo",
        action="append",
        nargs="+",
        required=True,
        help="CSVs con el juego en la salida directa (mínimo 3, intercalados con --motor)",
    )
    parser.add_argument(
        "--motor",
        action="append",
        nargs="+",
        required=True,
        help="CSVs con el juego en el cable y GameChain activo (mínimo 3, intercalados con --directo)",
    )
    parser.add_argument(
        "--no-order-check",
        action="store_true",
        help="Omite la validación temporal de intercalado por mtime",
    )
    args = parser.parse_args()

    directo_paths = flatten(args.directo)
    motor_paths = flatten(args.motor)
    if len(directo_paths) < 3 or len(motor_paths) < 3:
        parser.error("Se requieren al menos 3 capturas con --directo y 3 capturas con --motor.")
    if abs(len(directo_paths) - len(motor_paths)) > 1:
        parser.error("Las capturas intercaladas deben estar balanceadas entre --directo y --motor.")
    if not args.no_order_check:
        try:
            check_interleaved(directo_paths, motor_paths)
        except ValueError as exc:
            parser.error(str(exc))

    directo_results = [fps_metrics(p) for p in directo_paths]
    motor_results = [fps_metrics(p) for p in motor_paths]
    games = {r[0] for r in directo_results + motor_results}
    if len(games) != 1:
        parser.error("Todas las capturas deben corresponder al mismo ejecutable del juego.")

    columns_used = sorted({r[3] for r in directo_results + motor_results})
    med_directo = statistics.median(r[1] for r in directo_results)
    med_motor = statistics.median(r[1] for r in motor_results)
    low_directo = statistics.median(r[2] for r in directo_results)
    low_motor = statistics.median(r[2] for r in motor_results)

    impact = 100.0 * (med_directo - med_motor) / med_directo
    low_impact = 100.0 * (low_directo - low_motor) / low_directo
    print(f"juego={next(iter(games))} columna={','.join(columns_used)} n_directo={len(directo_results)} n_motor={len(motor_results)}")
    print(f"mediana_directo={med_directo:.2f} FPS (1%_low={low_directo:.2f} FPS)")
    print(f"mediana_motor={med_motor:.2f} FPS (1%_low={low_motor:.2f} FPS)")
    print(f"caida_mediana={impact:.3f}% caida_1%_low={low_impact:.3f}%")
    return 0 if impact < 1.0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
