"""Private station only. Requires PyQt5. Never submits keystrokes to an application."""
import threading
import time

import win32clipboard
import win32process
import station


def run_private():
    station.verify()
    from PyQt5.QtCore import Qt, qVersion
    from PyQt5.QtGui import QImage
    from PyQt5.QtTest import QTest
    from PyQt5.QtWidgets import QApplication, QTextEdit

    work = station.lab / (station.station_name() + "-images")
    work.mkdir()
    app = QApplication([])
    expected = QImage(str(station.root / "assets/tieu-2/icon-256.png"))
    assert not expected.isNull() and app.platformName() == "windows"
    print("Qt", qVersion(), app.platformName())

    class Receiver(QTextEdit):
        def __init__(self):
            super().__init__()
            self.images = []

        def insertFromMimeData(self, data):
            if data.hasImage():
                image = data.imageData()
                if not isinstance(image, QImage):
                    image = image.toImage()
                self.images.append(image)

    receiver = Receiver()
    receiver.show()
    app.processEvents()
    exe = station.root / "tests/TieU.Input.Tests/bin/Release/net48/TieU.Input.Tests.exe"
    _, child = station.start([exe, "--private-images"])
    end = time.monotonic() + 20
    results = []
    try:
        for case, hold in [("free", 0), ("immediate", 0.19), ("reader", 0.19),
                           ("window", 0.22), ("held", 1.1)]:
            def wait(step):
                path = work / (case + "." + step)
                while not path.exists():
                    if time.monotonic() > end or win32process.GetExitCodeProcess(child) != 259:
                        raise RuntimeError("no response " + case + "." + step)
                    app.processEvents()
                    time.sleep(0.002)
                return path

            wait("ready")
            station.verify()
            app.processEvents()
            locked = threading.Event()
            closed = threading.Event()
            handle = int(receiver.winId()) if case == "window" else 0

            def reader():
                station.verify()
                win32clipboard.OpenClipboard(handle)
                try:
                    locked.set()
                    time.sleep(hold)
                finally:
                    win32clipboard.CloseClipboard()
                    closed.set()

            if hold:
                worker = threading.Thread(target=reader)
                worker.start()
                assert locked.wait(1)
            receiver.images.clear()
            (work / (case + ".go")).touch()
            result = wait("result").read_text().split()
            if result[1] == "1":
                # Local Qt events target this instance only. No Win32 key injection.
                QTest.keyClick(receiver, Qt.Key_V, Qt.ControlModifier)
            if hold:
                worker.join()
                assert closed.is_set(), "reader lost its clipboard lock"
            exact = len(receiver.images) == 1 and (
                receiver.images[0].convertToFormat(QImage.Format_ARGB32)
                == expected.convertToFormat(QImage.Format_ARGB32)
            )
            print(case, *result, "Qt images", len(receiver.images), "pixels match", exact)
            # A Qt build that retries internally might also accept the old
            # immediate path. This is an observation, not a required failure.
            if case != "immediate":
                results.append((case, result[:2], exact))
            (work / (case + ".done")).touch()
        while win32process.GetExitCodeProcess(child) == 259 and time.monotonic() < end:
            app.processEvents()
            time.sleep(0.005)
        assert win32process.GetExitCodeProcess(child) == 0
        assert results == [
            ("free", ["Sent", "1"], True),
            ("reader", ["Sent", "1"], True),
            ("window", ["Sent", "1"], True),
            ("held", ["ClipboardBusy", "0"], False),
        ], results
        print("PASS Qt image transfer and busy cancellation")
    finally:
        child.Close()
        receiver.close()


if __name__ == "__main__":
    station.run(run_private, timeout=30)
