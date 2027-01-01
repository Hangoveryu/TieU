"""Synthetic data only. Never discover or load the user's diagnosis files."""

import contextlib
import io
import json
from pathlib import Path
import tempfile
import unittest

import report


def series(start=28_000_000, elapsed=10_080):
    return [start, elapsed] + [0] * 112


def payload(pc, phone=None):
    return json.dumps({"version": 1, "desktop": pc, "phone": phone}).encode()


def daily_writes(days=7):
    pc, phone = series(elapsed=days * 1440), series(elapsed=days * 1440)
    for day in range(days):
        start = 2 + day * 16
        pc[start:start + 6] = [90, 0, 0, 1, 1, 1]
        phone[start:start + 10] = [90, 90, 90, 0, 0, 0, 0, 1, 1, 1]
    return pc, phone


class ReportTest(unittest.TestCase):
    def setUp(self):
        root = tempfile.TemporaryDirectory(prefix="synthetic-tieu-")
        self.addCleanup(root.cleanup)
        self.path = Path(root.name) / "sync-week.json"

    def invoke(self, *args):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            rc = report.main(args)
        self.assertNotIn(str(self.path.parent), err.getvalue() + out.getvalue())
        self.assertNotIn("UNEXPECTED", err.getvalue() + out.getvalue())
        return rc, out.getvalue(), err.getvalue()

    def good(self, pc, phone=None):
        data = payload(pc, phone)
        self.path.write_bytes(data)
        rc, out, err = self.invoke(self.path)
        self.assertEqual((rc, err), (0, ""))
        self.assertEqual(self.path.read_bytes(), data)
        return out

    def bad(self, raw):
        self.path.write_bytes(raw)
        rc, out, err = self.invoke(self.path)
        self.assertEqual((rc, out), (1, ""))
        self.assertNotIn("Traceback", err)

    def test_one_named_regular_file(self):
        self.assertEqual(self.invoke()[0], 2)
        self.assertEqual(self.invoke(self.path, self.path)[0], 2)
        self.assertEqual(self.invoke(self.path)[0], 1)
        other = self.path.with_name("UNEXPECTED.json")
        other.write_bytes(payload(series()))
        self.assertEqual(self.invoke(other)[0], 1)
        self.path.mkdir()
        self.assertEqual(self.invoke(self.path)[0], 1)

    def test_reject_indirection(self):
        other = self.path.with_name("UNEXPECTED.json")
        other.write_bytes(payload(series()))
        try:
            self.path.symlink_to(other)
        except OSError:
            self.skipTest("Cannot create a test symlink on this account")
        self.assertEqual(self.invoke(self.path)[0], 1)

    def test_reject_hard_link(self):
        other = self.path.with_name("UNEXPECTED.json")
        other.write_bytes(payload(series()))
        self.path.hardlink_to(other)
        self.assertEqual(self.invoke(self.path)[0], 1)

    def test_8k_boundary(self):
        data = payload(series()).ljust(8192)
        self.path.write_bytes(data)
        self.assertEqual(self.invoke(self.path)[0], 0)
        self.bad(data + b" ")

    def test_malformed_and_private_fields_are_not_echoed(self):
        raw = payload(series())
        for bad in (b'', b'UNEXPECTED', b'\xff', b'{}', b'null', b'[]', raw + raw, b'[' * 1800,
                    raw.replace(b'{', b'{"version":1,'), raw.replace(b'{', b'{"UNEXPECTED":"x",'),
                    raw.replace(b'"version": 1', b'"version": true'), raw.replace(b'1,', b'2,', 1)):
            self.bad(bad)

    def test_strict_counters_on_both_sides(self):
        for value in (True, -1, 1.0, 1_000_000_001, float("nan"), float("inf"), None, "UNEXPECTED", [], {}):
            invalid = series()
            invalid[-1] = value
            self.bad(payload(invalid))
            self.bad(payload(series(), invalid))
        for invalid in (series(0), series(1_000_000_001), series(elapsed=10_081),
                        series() + [0], series()[:-1], None, {}):
            self.bad(payload(invalid))

    def test_day_boundaries(self):
        for day in range(1, 7):
            pc = series(elapsed=day * 1440 - 1)
            pc[2 + day * 16 + 3] = 9
            self.bad(payload(pc))
            pc[1] += 1
            out = self.good(pc)
            self.assertIn(f"第 {day + 1} 天", out)
            self.assertIn("入队 9", out)
        self.good(series(1, 0), series(1_000_000_000))

    def test_duration_limits(self):
        row = series()
        row[2] = 86_401
        self.bad(payload(row))
        row[2:5] = [86_400, 86_400, 86_400]
        self.good(row, row)
        row[2] -= 1
        self.bad(payload(series(), row))

    def test_missing_phone_is_not_zero(self):
        out = self.good(series(elapsed=13))
        self.assertIn("未收到诊断汇总", out)
        self.assertIn("尚未收齐", out)
        self.assertNotIn("第 2 天", out)
        self.assertNotIn("零漏收", out)

    def test_both_directions_and_totals(self):
        pc, phone = series(), series()
        pc[2:18] = [3600, 2, 2, 3, 5, 4, 1, 0, 0, 1, 0, 1, 1, 2, 3, 1]
        pc[-16:] = [1, 0, 0, 1, 2, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0]
        phone[2:18] = [7200, 3600, 3000, 1, 1, 3, 2, 4, 7, 2, 3, 1, 2, 3, 4, 5]
        out = self.good(pc, phone)
        for phrase in ("电脑 7 次，手机 5 次", "在线 1:00:01", "断线/重连 2/2", "入队 4", "手机来件 7",
                       "实时/重连写入 5/2", "写入超过 15 秒 1", "跨页中断 3", "读取中断 3",
                       "失败或未核验 2", "实时/解锁写入 2/3", "待解锁更新 5", "剪贴板占用 1",
                       "Shizuku", "不能用两端计数之差推算漏收率"):
            self.assertIn(phrase, out)
        self.assertNotIn("尚未收齐", out)

    def test_separate_windows(self):
        out = self.good(series(1000, 720), series(3000, 7))
        self.assertIn("尚无重叠", out)
        self.assertIn("双向样本不足", out)
        self.assertIn("无有效观测", out)

    def test_full_window_with_observation_gap(self):
        pc, phone = series(), series()
        pc[2:8] = [1, 0, 0, 2, 3, 2]
        phone[2:5] = [60, 30, 10]
        phone[9:12] = [3, 2, 2]
        out = self.good(pc, phone)
        self.assertIn("没有记录到电脑在线时长", out)
        self.assertIn("没有记录到手机读取就绪时长", out)
        self.assertNotIn("未见明确故障信号", out)

    def test_weekly_conclusion_requires_daily_coverage(self):
        pc, phone = daily_writes()
        self.assertIn("汇总未见明确失败", self.good(pc, phone))
        phone[2 + 9] = 0
        self.assertIn("手机 6/7", self.good(pc, phone))
        self.assertIn("缺少双向写入样本", self.good(pc, phone))
        pc[2 + 12] = 1
        self.assertIn("需排查", self.good(pc, phone))

    def test_partial_week_does_not_conclude_stability(self):
        partial = self.good(series(elapsed=600), series(elapsed=300))
        self.assertIn("暂不能判断整周稳定性", partial)
        self.assertNotIn("未见明确失败", partial)

    def test_review_in_progress_uses_individual_days(self):
        pc, phone = daily_writes(5)
        self.assertNotIn("有缺测", self.good(pc, phone))
        phone[1] -= 1
        phone[2 + 16 + 9] = 0
        out = self.good(pc, phone)
        self.assertIn("提前复盘", out)
        self.assertIn("电脑 5/6、手机 4/5", out)
        self.assertIn("第 2 天没有记录到手机成功写入", out)
        self.assertNotIn("第 6 天没有记录到", out)
        self.assertNotIn("第 7 天", out)
        self.assertNotIn("汇总未见明确失败", out)

    def test_partial_day_can_supply_a_sample_but_is_not_yet_a_gap(self):
        pc, phone = daily_writes()
        phone[1] -= 1
        self.assertIn("电脑 7/7、手机 7/7", self.good(pc, phone))
        phone[2 + 6 * 16 + 9] = 0
        out = self.good(pc, phone)
        self.assertIn("电脑 7/7、手机 6/7", out)
        self.assertNotIn("有缺测", out)
        self.assertNotIn("第 7 天没有记录到", out)
        phone[1] += 1
        out = self.good(pc, phone)
        self.assertIn("第 7 天没有记录到手机成功写入", out)
        self.assertNotIn("未结束的当天", out)

    def test_no_incoming_is_distinct_from_incoming_without_write(self):
        pc, phone = daily_writes(3)
        for side, incoming, written, device in ((pc, 4, 5, "电脑"), (phone, 8, 9, "手机")):
            side[2 + incoming] = side[2 + written] = side[2 + 16 + written] = 0
            out = self.good(pc, phone)
            self.assertIn(f"第 1 天没有记录到{device}成功写入，该端也没有来件入库记录", out)
            self.assertIn(f"第 2 天没有记录到{device}成功写入，该端有来件入库", out)
            self.assertNotIn("第 3 天没有记录到", out)

    def test_shifted_full_weeks_do_not_prove_common_daily_writes(self):
        pc, phone = daily_writes()
        for shift, expected in ((1, "167:59:00"), (10_079, "0:01:00"), (10_080, "0:00:00")):
            phone[0] = pc[0] + shift
            out = self.good(pc, phone)
            self.assertIn("两端观察期不同", out)
            self.assertIn(f"重叠 {expected}", out)
            self.assertIn("电脑 7/7、手机 7/7", out)
            self.assertNotIn("每天都有双向写入", out)
            self.assertNotIn("汇总未见明确失败", out)

    def test_connection_changes_are_not_user_failures(self):
        for side, field in ((0, 1), (0, 2), (1, 3), (1, 4)):
            pair = daily_writes()
            pair[side][2 + field] = 1
            out = self.good(*pair)
            self.assertIn("记录到连接状态变化", out)
            self.assertIn("重拨不会重复计为断线", out)
            self.assertIn("不能据此判断实际粘贴是否受阻", out)
            self.assertIn("不代表断线时长", out)
            self.assertIn("实测恢复后首次直接粘贴", out)
            self.assertNotIn("汇总未见明确失败", out)
            self.assertNotIn("需排查", out)

    def test_missing_phone_preserves_pc_findings(self):
        pc = series(elapsed=200)
        pc[2 + 1] = pc[2 + 12] = 1
        out = self.good(pc)
        self.assertIn("提前复盘", out)
        self.assertIn("需排查", out)
        self.assertIn("记录到连接状态变化", out)
        self.assertIn("电脑 0/1", out)
        self.assertNotIn("手机 0/", out)

    def test_received_is_not_written_and_delayed_writes_count(self):
        pc, phone = daily_writes()
        pc[2 + 5] = phone[2 + 9] = 0
        pc[2 + 6] = phone[2 + 10] = 1
        self.assertIn("电脑 7/7、手机 7/7", self.good(pc, phone))
        for day in range(7):
            pc[2 + 16 * day + 5] = pc[2 + 16 * day + 6] = 0
        out = self.good(pc, phone)
        self.assertIn("电脑 0/7、手机 7/7", out)
        self.assertIn("双向样本不足", out)
        self.assertNotIn("没有记录到手机成功写入", out)


if __name__ == "__main__":
    unittest.main()
