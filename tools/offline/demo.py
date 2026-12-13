"""Print a compact, path-free report of the existing synthetic pipe probe."""

from pathlib import Path
import runpy
import subprocess
import sys


def main():
    if len(sys.argv) != 1:
        print("Usage: python3 -I -S -B tools/offline/demo.py", file=sys.stderr)
        return 2
    try:
        probe = Path(__file__).resolve().parent / "kit" / "probe.py"
        result = runpy.run_path(str(probe))["run_demo"]()
        peers = result["peers"]
        before, after = [event["position"] for event in peers["A"]["events"]
                         if event["kind"] == "location"]
        frames = sum(len(peer["events"]) for peer in peers.values())
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as exc:
        print(f"Offline demo failed ({type(exc).__name__}). Check the probe and fixture.",
              file=sys.stderr)
        return 1
    print("Fury | synthetic Python demo, not the game or Rust server")
    print(f"A saw B at {before}.")
    print(f"B left and rejoined. A stayed connected and saw B at {after}.")
    print(f"{frames} frames checked over pipes. No game files or network used.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
