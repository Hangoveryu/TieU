"""Read one explicitly named TieU seven-day snapshot. No history or network access."""

from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import stat
import sys


NAME = "sync-week.json"
LIMIT = 8192
DAY = 24 * 60
WEEK = 7 * DAY
WIDTH = 16
MAX_COUNTER = 1_000_000_000
FIELDS = {"version", "desktop", "phone"}


def _unique_fields(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs) or obj.keys() != FIELDS:
        raise ValueError
    return obj


def _forbidden(_):
    raise ValueError


def _validate(values, phone):
    if type(values) is not list or len(values) != 2 + WIDTH * 7:
        raise ValueError
    # JSON booleans are not counters, even though bool subclasses int.
    if any(type(n) is not int or not 0 <= n <= MAX_COUNTER for n in values):
        raise ValueError
    if values[0] == 0 or values[1] > WEEK:
        raise ValueError
    if any(values[2 + (values[1] // DAY + 1) * WIDTH:]):
        raise ValueError
    # Mirror WeekFile.Valid so invalid time fields cannot inflate coverage.
    for i in range(2, len(values), WIDTH):
        if values[i] > 86_400 or (phone and max(values[i + 1:i + 3]) > values[i]):
            raise ValueError


def read_snapshot(path):
    path = Path(path).absolute()
    if path.name != NAME or path.anchor.startswith(("\\\\", "//")):
        raise ValueError
    # Check parents first, so an indirect path cannot silently point at a share.
    for part in (*reversed(path.parents), path):
        meta = part.lstat()
        if (stat.S_ISLNK(meta.st_mode)
                or getattr(meta, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
            raise ValueError
    if not stat.S_ISREG(meta.st_mode) or meta.st_size > LIMIT or meta.st_nlink != 1:
        raise ValueError
    with path.open("rb") as source:
        raw = source.read(LIMIT + 1)
    if len(raw) > LIMIT:
        raise ValueError
    obj = json.loads(raw.decode("utf-8-sig"), object_pairs_hook=_unique_fields,
                     parse_float=_forbidden, parse_constant=_forbidden)
    if type(obj) is not dict or type(obj["version"]) is not int or obj["version"] != 1:
        raise ValueError
    _validate(obj["desktop"], False)
    if obj["phone"] is not None:
        _validate(obj["phone"], True)
    return obj


def _local(minutes):
    # Windows' local-time conversion supports a narrower range than the format.
    instant = datetime(1970, 1, 1, tzinfo=timezone.utc) + timedelta(minutes=minutes)
    try:
        return instant.astimezone().strftime("%Y-%m-%d %H:%M")
    except (OSError, ValueError, OverflowError):
        return instant.strftime("%Y-%m-%d %H:%M UTC")


def _duration(seconds):
    hours, rest = divmod(seconds, 3600)
    return f"{hours}:{rest // 60:02}:{rest % 60:02}"


def _desktop(row):
    (online, drops, reconnects, queued, received, live, resumed, history, local,
     timing, protected, busy, failed, network, pending, slow) = row
    summary = (f"在线 {_duration(online)}  断线/重连 {drops}/{reconnects}  "
               f"入队 {queued}  手机来件 {received}  实时/重连写入 {live}/{resumed}")
    detail = (("仅历史", history), ("电脑优先", local), ("超时或偏时", timing),
              ("受保护", protected), ("剪贴板占用", busy), ("失败或中止", failed),
              ("传输异常", network), ("跨页中断", pending), ("写入超过 15 秒", slow))
    return summary, detail


def _phone(row):
    (running, online, ready, drops, reconnects, lost, recovered, saved, received,
     live, unlocked, skipped, failed, pauses, ended, held) = row
    summary = (f"运行/在线/读取就绪 {_duration(running)}/{_duration(online)}/{_duration(ready)}  "
               f"自动保存 {saved}  电脑来件 {received}  实时/解锁写入 {live}/{unlocked}")
    detail = (("断线", drops), ("重连", reconnects), ("读取中断", lost), ("读取恢复", recovered),
              ("跳过写入", skipped), ("失败或未核验", failed), ("主动暂停", pauses),
              ("异常结束或到限", ended), ("待解锁更新", held))
    return summary, detail


def _days(values):
    # A write may already be present in the first minute of a new day.
    return min(7, values[1] // DAY + 1)


def _overlap(desktop, phone):
    return max(0, min(sum(desktop[:2]), sum(phone[:2])) - max(desktop[0], phone[0]))


def _days_with(data, indices):
    return {day + 1 for day in range(_days(data))
            if any(data[2 + WIDTH * day + i] for i in indices)}


def _missing_days(data, indices):
    # The unfinished day can contribute a sample, but is not a gap yet.
    complete = set(range(1, data[1] // DAY + 1))
    return sorted(complete - _days_with(data, indices))


def _section(lines, label, values, describe):
    start, elapsed = values[:2]
    count = _days(values)
    progress = "已到第七天结束" if elapsed == WEEK else f"最后记录到第 {count} 天"
    lines.extend(["", f"{label}  {_local(start)} 至 {_local(start + elapsed)}  {progress}"])
    rows = [values[i:i + WIDTH] for i in range(2, 2 + WIDTH * count, WIDTH)]
    totals = tuple(map(sum, zip(*rows)))
    for number, row in enumerate([*rows, totals] if count > 1 else rows, 1):
        name = f"第 {number} 天" if number <= count else "合计  "
        if not any(row):
            lines.append(f"  {name}  无有效观测")
            continue
        summary, detail = describe(row)
        lines.append(f"  {name}  {summary}")
        extra = "，".join(f"{key} {n}" for key, n in detail if n)
        if extra:
            lines.append(f"          {extra}")
    return totals


def _assessment(desktop, phone):
    # Each device has its own observation boundary. Do not try to match
    # individual copies by looking for equal totals or coincident days.
    desktop_writes = len(_days_with(desktop, (5, 6)))
    coverage = f"有写入成功记录的天数  电脑 {desktop_writes}/{_days(desktop)}"
    notes = []
    partial = desktop[1] < WEEK or (phone is not None and phone[1] < WEEK)
    if partial:
        notes.append("提前复盘，观察期未满七天，暂不能判断整周稳定性。")
    if phone is None:
        notes.append("仅收到电脑记录，暂时无法判断双向稳定性。")
    else:
        phone_writes = len(_days_with(phone, (9, 10)))
        coverage += f"、手机 {phone_writes}/{_days(phone)}"
        if desktop[:2] != phone[:2]:
            overlap = _overlap(desktop, phone)
            notes.append(f"两端观察期不同，按分钟计算重叠 {_duration(overlap * 60)}，汇总涵盖各自全部时段。")
        if any(_missing_days(side, fields) for _, side, fields, _ in _coverage_fields(desktop, phone)):
            notes.append("已结束的观测日中有缺测或缺少双向写入样本。")
    if _days_with(desktop, (11, 12, 13, 14)) or (phone and _days_with(phone, (12, 14))):
        notes.append("存在写入未确认、传输异常或服务中止，需排查下方明细。")
    if _days_with(desktop, (1, 2)) or (phone and _days_with(phone, (3, 4))):
        notes.append("记录到连接状态变化，不能据此判断实际粘贴是否受阻。")
    if _days_with(desktop, (9, 15)) or (phone and _days_with(phone, (5, 6))):
        notes.append("需核对读取恢复、时钟或写入延迟。")
    if not notes:
        notes.append("两端各自七天均有写入记录，汇总未见明确失败。仍需核实实际粘贴体验。")
    if partial:
        coverage += "（分母含已开始但未结束的当天）"
    return "\n".join([*notes, coverage + "。"])


def _coverage_fields(desktop, phone):
    # Only compare a receiver's own daily totals. A local day can straddle
    # a different device's day boundary, and queued updates can cross days.
    yield "电脑在线时长", desktop, (0,), None
    yield "电脑成功写入", desktop, (5, 6), 4
    if phone is not None:
        yield "手机在线时长", phone, (1,), None
        yield "手机读取就绪时长", phone, (2,), None
        yield "手机成功写入", phone, (9, 10), 8


def report(snapshot):
    desktop, phone = snapshot["desktop"], snapshot["phone"]
    lines = ["贴友 · 七天同步诊断", "各端从开始诊断起每 24 小时为一天。默认显示电脑本地时间，时长按时、分、秒显示。"]
    pc = _section(lines, "电脑", desktop, _desktop)
    if phone is None:
        lines.extend(["", "手机  未收到诊断汇总，无法核对手机的采集与写入。"])
        phone_result = "手机暂无汇总"
    else:
        mobile = _section(lines, "手机", phone, _phone)
        phone_result = f"手机 {mobile[9] + mobile[10]} 次"
    lines.insert(1, f"系统剪贴板写入成功记录  电脑 {pc[5] + pc[6]} 次，{phone_result}。")
    lines.insert(1, _assessment(desktop, phone))

    checks = []
    if phone is None:
        checks.append("确认手机已授权七天诊断，两端已配对、联网并运行同步。")
    else:
        if not _overlap(desktop, phone):
            checks.append("按分钟统计，两端尚无重叠的观察时段，不能直接对照。")
        if mobile[5] or mobile[14] or not mobile[2]:
            checks.append("核对手机后台活动权限、Shizuku、自动读取状态和系统后台时限。")
        if mobile[12] or (mobile[8] and not (mobile[9] or mobile[10])):
            checks.append("检查手机自动更新开关、解锁后的首贴和本机较新复制。")
        if _overlap(desktop, phone) and ((pc[3] and not mobile[8]) or (mobile[7] and not pc[4])):
            checks.append("有发送侧活动，但对端没有对应方向的入库记录。先核对时间范围与离线队列。")
    if not pc[0] or pc[1] or pc[2] or pc[13] or pc[14] or (phone and (mobile[3] or mobile[4])):
        checks.append("核对局域网、休眠和重连后的补传，实测恢复后首次直接粘贴。")
    if pc[9] or pc[15]:
        checks.append("检查两端自动校时，并复测短时断连后 30 秒内的第一条复制。")
    if pc[11] or pc[12] or (pc[4] and not (pc[5] or pc[6])):
        checks.append("检查电脑自动更新、剪贴板占用和同步页最近收件提示。")
    if (not pc[3] or not pc[4] or not (pc[5] or pc[6])
            or (phone and (not mobile[7] or not mobile[8] or not (mobile[9] or mobile[10])))):
        checks.append("双向样本不足，建议用无敏感信息的文字各做一次直接粘贴。")
    if desktop[1] != WEEK or phone is None or phone[1] != WEEK:
        checks.append("尚未收齐两端七天的汇总，结论仅限现有记录。")
    for label, side, fields, incoming in _coverage_fields(desktop, phone):
        gaps = _missing_days(side, fields)
        if gaps and incoming is None:
            checks.append(f"第 {'、'.join(map(str, gaps))} 天没有记录到{label}，无法判断相应时段的稳定性。")
        elif gaps:
            received = _days_with(side, (incoming,))
            for has_items, reason in (
                    (False, "该端也没有来件入库记录，缺少可判断的样本。"),
                    (True, "该端有来件入库，需核对仅历史、保护规则、解锁等待或写入异常。")):
                days = [str(d) for d in gaps if (d in received) == has_items]
                if days:
                    checks.append(f"第 {'、'.join(days)} 天没有记录到{label}，{reason}")
    lines.extend(["", "复盘建议"])
    lines.extend("  · " + text for text in checks or ["实测双向直接粘贴和锁屏后的首次粘贴。"])
    lines.extend([
        "",
        "按日计数不含剪贴板正文。起止时间只表示记录进度，不能证明全程在线。",
        "电脑在线只累计相隔不超过 30 秒的相邻认证交换，手机按连接状态累计，可能含休眠。两者之差不代表断线时长。",
        "断线和重连按各端状态变化计数，持续断开时重拨不会重复计为断线。暂停或重启可使断线与重连次数不等。",
        "两端次数不能相加或相减推断实际中断，汇总没有单次中断的时刻、时长和原因。",
        "入库含补传，连续多条可能只写入最后一条，保护性跳过也会保留历史。跨版本累计无法分辨每个版本的表现。",
        "未被系统通知的复制、实际粘贴结果均无法从汇总确认。不能用两端计数之差推算漏收率。",
    ])
    return "\n".join(lines)


def main(args):
    if len(args) != 1:
        print("请指定一个本地 sync-week.json 文件。", file=sys.stderr)
        return 2
    try:
        result = report(read_snapshot(args[0]))
    except (OSError, ValueError, OverflowError, RecursionError):
        # Parser, decoder and OS errors may contain input text or a personal path.
        print("诊断文件不可用或格式不符合要求，未输出文件内容。", file=sys.stderr)
        return 1
    print(result)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
