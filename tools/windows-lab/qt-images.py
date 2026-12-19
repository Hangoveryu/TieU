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
            if self.text_case:
                super().insertFromMimeData(data)
            elif data.hasImage():
                image = data.imageData()
                if not isinstance(image, QImage):
                    image = image.toImage()
                self.images.append(image)

    receiver = Receiver()
    receiver.show()
    app.processEvents()
    exe = station.root / "tests/TieU.Input.Tests/bin/Release/net48/TieU.Input.Tests.exe"
    _, child = station.start([exe, "--private-images"])
    end = time.monotonic() + 45
    results = []
    try:
        for case, hold in [("free", 0), ("immediate", 0.19), ("reader", 0.19),
                           ("window", 0.22), ("long-reader", 0.42), ("held", 1.1),
                           ("text-free", 0), ("text-immediate", 0.19), ("text-reader", 0.19),
                           ("text-window", 0.22), ("text-long-reader", 0.42),
                           ("text-delayed", 0), ("text-held", 1.1)]:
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
            handle = int(receiver.winId()) if case in ("window", "text-window") else 0

            def reader():
                station.verify()
                win32clipboard.OpenClipboard(handle)
                try:
                    locked.set()
                    time.sleep(hold)
                finally:
                    win32clipboard.CloseClipboard()
                    closed.set()

            receiver.clear()
            receiver.text_case = case.startswith("text-")
            receiver.images.clear()
            if hold:
                worker = threading.Thread(target=reader)
                worker.start()
                assert locked.wait(1)
            (work / (case + ".go")).touch()
            result = wait("result").read_text().split()
            if result[1] == "1":
                # Local Qt events target this instance only. No Win32 key injection.
                QTest.keyClick(receiver, Qt.Key_V, Qt.ControlModifier)
            if hold:
                worker.join()
                assert closed.is_set(), "reader lost its clipboard lock"
            actual = receiver.toPlainText()
            if receiver.text_case:
                exact = not receiver.images and actual == "贴友合成文字 · " + case
                print(case, *result, "Qt text match", exact)
            else:
                exact = not actual and len(receiver.images) == 1 and (
                    receiver.images[0].convertToFormat(QImage.Format_ARGB32)
                    == expected.convertToFormat(QImage.Format_ARGB32)
                )
                print(case, *result, "Qt images", len(receiver.images), "pixels match", exact)
            if result[1] == "0":
                assert not actual and not receiver.images
            # A Qt build that retries internally might also accept the old
            # immediate path. This is an observation, not a required failure.
            if case not in ("immediate", "text-immediate"):
                results.append((case, result[:2], exact, result[3]))
            (work / (case + ".done")).touch()
        while win32process.GetExitCodeProcess(child) == 259 and time.monotonic() < end:
            app.processEvents()
            time.sleep(0.005)
        assert win32process.GetExitCodeProcess(child) == 0
        assert results == [
            ("free", ["Sent", "1"], True, "clear"),
            ("reader", ["Sent", "1"], True, "clear"),
            ("window", ["Sent", "1"], True, "clear"),
            ("long-reader", ["Sent", "1"], True, "clear"),
            ("held", ["ClipboardBusy", "0"], False, "none"),
            ("text-free", ["Sent", "1"], True, "clear"),
            ("text-reader", ["Sent", "1"], True, "clear"),
            ("text-window", ["Sent", "1"], True, "clear"),
            ("text-long-reader", ["Sent", "1"], True, "clear"),
            ("text-delayed", ["Sent", "1"], True, "clear"),
            ("text-held", ["ClipboardBusy", "0"], False, "none"),
        ], results
        print("PASS Qt image and text transfer and busy cancellation")
    finally:
        child.Close()
        receiver.close()


if __name__ == "__main__":
    station.run(run_private, timeout=55)
