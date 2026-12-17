"""Run the WPF integration test in an isolated window station."""

import os
from pathlib import Path

import win32event
import win32process

import station


def test_panel():
    binary = Path("tests/TieU.Desktop.Tests/bin/Release/net48/TieU.Desktop.Tests.exe").resolve()
    outfile = station.lab / (station.station_name() + ".log")
    _, handle = station.start([binary])
    try:
        if win32event.WaitForSingleObject(handle, 110000) == win32event.WAIT_TIMEOUT:
            raise TimeoutError("WPF test timed out")
        if win32process.GetExitCodeProcess(handle):
            raise RuntimeError("WPF test failed")
    finally:
        handle.Close()
        if outfile.is_file():
            print(outfile.read_text(encoding="utf-8"))
            outfile.unlink()


if __name__ == "__main__":
    station.run(test_panel, 120)
