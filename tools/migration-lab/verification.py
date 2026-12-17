"""Synthetic PNG fixtures and an independent validator, using Python SQLite and Pillow."""
from contextlib import closing
from hashlib import sha256
from pathlib import Path
from dataclasses import dataclass, replace
import io, json, re, shutil, sqlite3, time
from PIL import Image, ImageDraw

TEXTS = [
    '追溯 · 旧库置顶 ✨',
    'https://example.invalid/item?item=23&kind=text',
    '换行保留\r\n\t冒号：全角、空格 和 😀',
    '百分比 50%_原样，反斜杠 \\ 与 "引号"',
    '较长的记录需要验证完整内容。' * 82 + '末尾标记',
    '组合字符 e\u0301 和预组合 é，不执行规范化',
]
def check(value, code):
    if not value:
        raise RuntimeError(code)

def samples(base):
    target = base / 'samples'
    target.mkdir()
    (target / 'texts.json').write_text(json.dumps(TEXTS, ensure_ascii=False), 'utf8')
    for index, size in enumerate(((480, 270), (73, 41), (350, 221)), 1):
        img = Image.new('RGBA', size, (12, 105, 160, 0 if index == 2 else 255))
        art = ImageDraw.Draw(img)
        art.rectangle((0, 0, size[0] // 2, size[1] - 1), fill=(178, 44, 77, 255))
        art.ellipse((3, 4, size[0] - 8, size[1] - 7), fill=(81, 205, 93, 175))
        img.save(target / f'{index}.png')
        img.resize((200, round(size[1] * 200 / size[0]))).save(target / f'{index}-thumb.png')

def inventory(folder):
    result = {}
    for path in sorted(folder.rglob('*')):
        check(path.resolve() == path, 'unexpected redirect in synthetic inputs')
        result[path.relative_to(folder).as_posix()] = sha256(path.read_bytes()).hexdigest() if path.is_file() else None
    return result

def ro(path):
    check(path.resolve() == path and path.is_file(), 'missing isolated database')
    return closing(sqlite3.connect(path.as_uri() + '?mode=ro&immutable=1', uri=True))

def prepare(base):
    original = base / 'old'
    with ro(original / 'clipboard.db') as c:
        check(c.execute('PRAGMA integrity_check').fetchall() == [('ok',)], 'legacy integrity')
        rows = c.execute('SELECT id,type,content,content_hash,image_path,pinned FROM clips ORDER BY id').fetchall()
        check(len(rows) == 8, 'legacy cardinality')
        check(rows[0][5] == rows[7][5] == 1, 'legacy pin state')
        for idx, kind, text, digest, image, _ in rows:
            if kind == 'text':
                check(text == TEXTS[idx - 1], 'legacy text')
                b = text.encode('utf8')
            else:
                path = Path(image)
                check(path.parent == original / 'images/originals' and path.resolve() == path, 'fixture path')
                b = path.read_bytes()
            check(sha256(b).hexdigest() == digest, 'legacy SHA-256')
        filename = Path(rows[-1][4]).name
    variants = {case: inventory(base / 'inputs' / case) for case in ('oversize', 'fallback')}
    for case in ['relocated', 'missing', 'tampered', 'invalid', 'badcrc', 'outside', 'expired']:
        root = base / 'inputs' / case
        root.mkdir(parents=True)
        shutil.copyfile(original / 'clipboard.db', root / 'clipboard.db')
        originals = root / 'images/originals'
        originals.mkdir(parents=True)
        for source in (original / 'images/originals').iterdir():
            if case != 'missing' or source.name != filename:
                shutil.copyfile(source, originals / source.name)
        img = originals / filename
        if case == 'tampered':
            img.write_bytes((base / 'samples/3.png').read_bytes())
        if case in ['invalid', 'badcrc', 'outside', 'expired']:
            with closing(sqlite3.connect(root / 'clipboard.db')) as db:
                if case in ('invalid', 'badcrc'):
                    png = bytearray(img.read_bytes())
                    if case == 'invalid':
                        png = png[:36]
                    else:
                        # Keep the PNG chunk structure valid, break the IDAT CRC and update the old DB hash.
                        png[png.index(b'IDAT') + 4] ^= 1
                    img.write_bytes(png)
                    db.execute('UPDATE clips SET content_hash=? WHERE id=8', (sha256(img.read_bytes()).hexdigest(),))
                elif case == 'outside':
                    db.execute('UPDATE clips SET image_path=? WHERE id=8', ('../images/originals/' + filename,))
                else:
                    db.execute('UPDATE clips SET created_at=? WHERE id IN (1,2)', (int(time.time()*1000) - 3*86400000,))
                db.commit()
        variants[case] = inventory(root)
    return {'old': inventory(original), 'inputs': variants}

@dataclass(frozen=True)
class Row:
    idx: int
    kind: int
    text: str
    digest: bytes
    source: str
    created: int
    pin: int
    width: int
    height: int
    byte_count: int
    png: bytes
    thumb: bytes

def current(path, backup):
    for suffix in ('-wal', '-shm', '-journal'):
        check(not Path(str(path) + suffix).exists(), 'unexpected sidecar after close')
    if backup:
        check(path.read_bytes()[18:20] == bytes((1, 1)), 'backup depends on external WAL')
    with ro(path) as db:
        check(db.execute('PRAGMA application_id').fetchone() == (0x54494555,), 'unexpected database type')
        check(db.execute('PRAGMA user_version').fetchone() == (2,), 'unexpected database version')
        check(db.execute('PRAGMA integrity_check').fetchall() == [('ok',)], 'database integrity')
        check(db.execute('PRAGMA foreign_key_check').fetchall() == [], 'dangling image')
        settings = dict(db.execute('SELECT key,value FROM settings'))
        check(not ({'autostart', 'has_launched'} & settings.keys()), 'unexpected v1 settings')
        data = db.execute('''SELECT c.id,kind,content,digest,source,created_at,pinned,width,height,byte_count,png,thumb
                              FROM clips c LEFT JOIN image_data ON clip_id=c.id ORDER BY c.id''')
        rows = [Row(*record) for record in data]
        for row in rows:
            if row.kind == 2:
                payload = row.png
                with Image.open(io.BytesIO(payload)) as image:
                    image.load()
                    check(image.format == 'PNG' and image.size == (row.width, row.height), 'original pixels')
                with Image.open(io.BytesIO(row.thumb)) as image:
                    image.load()
                    check(image.format == 'PNG' and 0 < max(image.size) <= 256, 'thumbnail pixels')
            else:
                check(row.kind in (0, 1) and row.png is None and row.thumb is None, 'text/image mix')
                payload = row.text.encode('utf8')
            check(len(payload) == row.byte_count and sha256(payload).digest() == row.digest, 'record digest or size')
        check(len({(r.digest, r.kind) for r in rows}) == len(rows), 'unexpected duplicate')
        return rows, settings

def compare_legacy(path, rows, removed=None):
    with ro(path) as db:
        old = db.execute('SELECT id,type,content,content_hash,created_at,pinned,image_path FROM clips ORDER BY id')
        kept = [r for r in old if r[0] != removed]
    check(len(kept) == len(rows), 'old/new count')
    for (idx, kind, text, sha, created, pin, recorded), row in zip(kept, rows):
        check((row.idx, row.text, row.digest.hex(), row.source, row.created, row.pin) ==
              (idx, text, sha, '', created, pin), 'old/new identity, content, timestamp or pin')
        check(row.kind == (2 if kind == 'image' else 1 if idx == 2 else 0), 'old/new type')
        if kind == 'image':
            image = path.parent / 'images/originals' / Path(recorded).name
            check(image.read_bytes() == row.png, 'old/new original bytes')

def finish(base, frozen, version):
    check(inventory(base / 'old') == frozen['old'], 'old application source altered')
    for case, original in frozen['inputs'].items():
        check(inventory(base / 'inputs' / case) == original, 'source changed during import')
    files = {}
    backups = {}
    for destination in sorted((base / 'dest').iterdir()):
        name = destination.name
        files[name] = current(destination / 'history.sqlite3', False)
        backups[name] = [current(b, True) for b in sorted(destination.glob('Backups/*.sqlite3'))]
    normal, options = files['fresh']
    check(options == {'retention_days': '1', 'theme': 'dark'}, 'legacy setting whitelist')
    compare_legacy(base / 'old/clipboard.db', normal)
    empty = ([], {})
    check(backups['fresh'] == [empty, files['fresh'], files['fresh']], 'pre-import and manual backups')
    for name in ['relocated', 'restore']:
        check(files[name] == files['fresh'] and backups[name] == [empty], 'relocated or restored content')
    compare_legacy(base / 'inputs/expired/clipboard.db', files['expired'][0], removed=2)
    check(backups['expired'] == [empty], 'expired import backup')
    prior, prefs = backups['merge'][0]
    check(len(prior) == 4 and len(backups['merge']) == 1, 'pre-merge count')
    check(files['rollback'] == (prior, prefs) and not backups['rollback'], 'pre-merge restore')
    after, local = files['merge']
    check(prefs == local == {'retention_days': '5', 'theme': 'light', 'shortcut': 'Ctrl+Alt+K',
                             'pause_until': '9223372036854775807', 'paste': '0', 'excluded': 'LocalOnly'},
          'local settings after merge')
    expected = {r.digest: r for r in prior}
    for row in normal:
        previous = expected.get(row.digest)
        if not previous:
            expected[row.digest] = row
        else:
            most_recent = previous if previous.created >= row.created else row
            expected[row.digest] = replace(most_recent, idx=previous.idx, pin=max(row.pin, previous.pin))
    check(len(after) == len(expected) == 10, 'merged cardinality')
    for item in after:
        want = expected[item.digest]
        keep_id = item.digest in {r.digest for r in prior}
        check(item == (want if keep_id else replace(want, idx=item.idx)), 'merged rows or attachments')
    check(files['implicit'][1] == {'theme': 'dark'} and len(files['implicit'][0]) == 9 and
          len(backups['implicit']) == 1 and len(backups['implicit'][0][0]) == 1, 'implicit retention')
    failures = ['missing', 'tampered', 'invalid', 'badcrc', 'outside', 'fallback', 'oversize', 'blocked']
    for name in failures:
        check(len(files[name][0]) == 1 and files[name][1] == {}, 'failure changed destination')
        check(backups[name] == ([] if name == 'blocked' else [files[name]]), 'failure backup content')
    trace = (base / 'checks.txt').read_text('utf8').splitlines()
    check(trace[-1].startswith('PASS '), 'WPF checks incomplete')
    imports = {}
    rejected = {}
    feedback = []
    for line in trace:
        parts = line.split()
        if parts[0] == 'import':
            imports[parts[1]] = dict(zip(['added', 'merged', 'images', 'settings', 'ms'], map(int, parts[2:])))
        elif parts[0] == 'rejected':
            rejected[parts[1]] = parts[2]
        elif parts[0] == 'feedback':
            feedback.append(parts[1])
    check(set(failures) == set(rejected), 'incomplete refusal tests')
    if (base / 'source.json').exists():
        check(sorted(feedback) == ['badcrc', 'missing', 'oversize'], 'incomplete actionable errors')
    for name in ('missing', 'oversize', 'badcrc'):
        diagnostic = (base / 'dest' / name / 'status.log').read_text('utf8').splitlines()
        pattern = r'[0-9:TZ.\-]+ ' + re.escape(version) + ' files ' + re.escape(rejected[name]) + r' [0-9A-F]{8}'
        check(len(diagnostic) == 1 and re.fullmatch(pattern, diagnostic[0]), 'unexpected diagnostic fields')
    counts = {'activeDatabases': len(files), 'standaloneBackups': sum(map(len, backups.values())),
              'wpfHarnessAssertions': int(trace[-1].split()[1]), 'failedImports': len(failures),
              'successfulImports': len(imports), 'legacyFiles': sum(bool(x) for x in frozen['old'].values())}
    return {'counts': counts, 'imports': imports, 'rejected': rejected, 'feedback': feedback}
