"""Exercise packaged Store -> real WPF import -> both rollback copies. Run from the repository root."""
import hashlib, io, json, os, shutil, struct, subprocess, sys, tarfile, uuid
from pathlib import Path
from xml.etree import ElementTree

ROOT = Path.cwd()
HERE = ROOT / 'tools/migration-lab'
LAB = ROOT / 'out/reviews/migration'
SOURCE = '30125a372787059673f9bf8e26cf32448f904147'
TOOLCHAIN = ROOT / 'out/toolchain'
PACKAGES = TOOLCHAIN / 'packages'
ARCHIVE = ROOT / 'dist/win-unpacked/resources/app.asar'
WASM = ARCHIVE.parent / 'sql.js/sql-wasm.wasm'
HASHES = {
    'app.asar': '018621b0182d7a3b939b5e8effdba0775bfd4f16d686954f78a88963a71114ec',
    'sql-wasm.wasm': '438c88f666dc054ce4e9395f80fe9db4218b1a3c379960454880f048a7898aed',
    'sqlite3.dll': '1f6993a4eb45403b6bf7145a1f08193634aea21b69b84ee8ce5ce2861e7ac94d',
}
sys.path.insert(0, str(ROOT / 'tools/windows-lab'))
import station
import win32event
import win32process

def check(ok, message):
    if not ok:
        raise RuntimeError(message)

def digest(data):
    return hashlib.sha256(data).hexdigest()

def regular(file):
    check(file.resolve() == file and file.is_file() and file.stat().st_nlink == 1, 'untrusted input')
    return file.read_bytes()

def create(file, data):
    check(file.is_relative_to(LAB) and file.resolve() == file, 'unexpected output')
    file.parent.mkdir(exist_ok=True, parents=True)
    with file.open('xb') as target:
        target.write(data)

def safe_env(base):
    env = dict(os.environ)
    for key in ('NODE_OPTIONS', 'NODE_PATH', 'ELECTRON_RUN_AS_NODE', 'NUGET_FALLBACK_PACKAGES'):
        env.pop(key, None)
    temp = base / 'temp'
    temp.mkdir(exist_ok=True)
    for key in ('LOCALAPPDATA', 'APPDATA', 'TEMP', 'TMP', 'HOME', 'USERPROFILE'):
        env[key] = str(temp)
    env.update({
        'GIT_NO_LAZY_FETCH': '1', 'GIT_TERMINAL_PROMPT': '0',
        'DOTNET_CLI_TELEMETRY_OPTOUT': '1', 'DOTNET_NOLOGO': '1', 'DOTNET_GENERATE_ASPNET_CERTIFICATE': 'false',
        'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE': 'true', 'DOTNET_ROOT': str(TOOLCHAIN / 'sdk'),
        'DOTNET_CLI_HOME': str(TOOLCHAIN / 'home'), 'NUGET_PACKAGES': str(PACKAGES),
        'DOTNET_SKIP_FIRST_TIME_EXPERIENCE': '1', 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH': '0',
    })
    return env

def extract_legacy(base):
    bundle, wasm = regular(ARCHIVE), regular(WASM)
    check(digest(bundle) == HASHES['app.asar'] and digest(wasm) == HASHES['sql-wasm.wasm'], '1.x package mismatch')
    header_size, size, payload, length = struct.unpack_from('<4I', bundle)
    check(header_size == 4 and size == payload + 4 and length < payload, 'ASAR header')
    tree = json.loads(bundle[16:16 + length])
    hashes = {}
    for name in ('package.json', 'src/main/store.js', 'node_modules/sql.js/package.json', 'node_modules/sql.js/dist/sql-wasm.js'):
        entry = tree
        for part in name.split('/'):
            entry = entry['files'][part]
        start = 8 + size + int(entry['offset'])
        content = bundle[start:start + entry['size']]
        check(digest(content) == entry['integrity']['hash'], 'ASAR member digest')
        hashes[name] = digest(content)
        if name == 'package.json':
            check(json.loads(content)['version'] == '1.0.2', 'wrong renderer package')
            continue
        create(base / 'legacy' / name, content)
    create(base / 'legacy/wasm/sql-wasm.wasm', wasm)
    create(base / 'legacy.cjs', regular(HERE / 'legacy.cjs'))
    version = json.loads((base / 'legacy/node_modules/sql.js/package.json').read_bytes())['version']
    return dict(modules=hashes, sqlJs=version)

def legacy(base, action):
    if action == 'rollback':
        dest = base / 'rollback-old'
        shutil.copytree(base / 'old', dest)
    elif action == 'generate':
        dest = base / 'old'
        dest.mkdir()
    else:
        check(action in ('oversize', 'fallback'), 'test profile')
        dest = base / 'inputs' / action
        dest.mkdir(parents=True)
    # Allow the old Store to save only in this new directory. Never pass it a user path.
    cmd = ['node', '--permission', '--allow-fs-read=' + str(base), '--allow-fs-write=' + str(dest),
           str(base / 'legacy.cjs'), action]
    p = subprocess.run(cmd, check=True, timeout=30, stdout=subprocess.PIPE, env=safe_env(base))
    return json.loads(p.stdout)

def extract_sources(base, build, files, current):
    git_env = {**os.environ, 'GIT_NO_LAZY_FETCH': '1', 'GIT_TERMINAL_PROMPT': '0'}
    if current:
        # A local development build must have its own identity even before a commit.
        raw = subprocess.check_output(['git', 'ls-files', '-z', '--cached', '--others', '--exclude-standard',
                                       '--', *files], env=git_env, timeout=30)
        members = {}
        for name in sorted(raw.decode('utf8').split('\0')):
            if not name:
                continue
            source = ROOT / name
            check(source.resolve().is_relative_to(ROOT) and not {'obj', 'bin'}.intersection(Path(name).parts),
                  'untrusted source member')
            if source.suffix not in ('.cs', '.csproj', '.json', '.xaml', '.manifest', '.config', '.ico', '.png', '.props'):
                continue
            data = regular(source)
            create(build / name, data)
            members[name] = digest(data)
        check(all(digest(regular(ROOT / name)) == sha for name, sha in members.items()), 'working files changed during copy')
        manifest = (json.dumps(members, sort_keys=True, indent=2) + '\n').encode('utf8')
        create(base / 'source.json', manifest)
        return 'worktree.' + digest(manifest)
    tar = subprocess.check_output(['git', 'archive', '--format=tar', SOURCE, *files], env=git_env, timeout=45)
    with tarfile.open(fileobj=io.BytesIO(tar), mode='r:') as repo:
        for member in repo:
            if member.isdir():
                continue
            path = build / member.name
            check(member.isfile() and path.resolve().is_relative_to(build), 'unsafe source tree entry')
            create(path, repo.extractfile(member).read())
    return SOURCE

def snapshot(base, current):
    env = safe_env(base)
    test = 'tests/TieU.Desktop.Tests/'
    files = ['src', 'Directory.Build.props', 'assets/tieu-2', test + 'packages.lock.json',
             test + 'TieU.Desktop.Tests.csproj']
    build = base / 'build'
    revision = extract_sources(base, build, files, current)
    # A frozen source tree has its own release number, independent of the working copy.
    version = ElementTree.parse(build / 'Directory.Build.props').findtext('PropertyGroup/Version')
    check(version and len(version.split('.')) == 3 and all(n.isdigit() for n in version.split('.')), 'snapshot version')
    sqlite = regular(TOOLCHAIN / 'sqlite/sqlite3.dll')
    check(digest(sqlite) == HASHES['sqlite3.dll'], 'native hash')
    create(build / 'out/toolchain/sqlite/sqlite3.dll', sqlite)
    create(build / test / 'Program.cs', regular(HERE / 'Program.cs'))
    # No configured HTTP source, audit feed or package download. Use the existing local cache.
    config = build / 'NuGet.config'
    create(config, b'<configuration><packageSources><clear /></packageSources></configuration>\n')
    project = build / test / 'TieU.Desktop.Tests.csproj'
    dotnet = TOOLCHAIN / 'sdk/dotnet.exe'
    # The snapshot sits under a live checkout. Never label an older snapshot with the checkout's new HEAD.
    common = ['--nologo', '-v:q', '-p:NuGetAudit=false', '-p:RestoreAdditionalProjectSources=',
              '-p:EnableSourceControlManagerQueries=false', '-p:EnableSourceLink=false',
              '-p:IncludeSourceRevisionInInformationalVersion=true', '-p:SourceRevisionId=' + revision]
    subprocess.run([dotnet, 'restore', project, '--locked-mode', '--configfile', config, '--source', PACKAGES, *common],
                   check=True, env=env, timeout=120)
    subprocess.run([dotnet, 'build', project, '-c', 'Release', '--no-restore', '--disable-build-servers',
                    '-p:UseSharedCompilation=false', *common], check=True, env=env, timeout=120)
    for csproj in build.glob('*/*/*.csproj'):
        obj = csproj.parent / 'obj'
        metadata = obj / 'Release/net48' / (csproj.stem + '.AssemblyInfo.cs')
        check(version + '+' + revision in metadata.read_text('utf8'), 'unidentified build')
        restore = json.loads((obj / 'project.assets.json').read_bytes())['project']['restore']
        check(list(restore['sources']) == [str(PACKAGES)], 'unexpected NuGet source')
    files = {}
    for item in (project.parent / 'bin/Release/net48').iterdir():
        check(item.is_file() and item.suffix in ('.dll', '.exe', '.config', '.pdb'), 'unrecognized build product')
        buf = regular(item)
        files[item.name] = digest(buf)
        create(base / 'portable' / item.name, buf)
    check(files['sqlite3.dll'] == HASHES['sqlite3.dll'], 'output library mismatch')
    create(base / 'portable/portable.flag', base.name.encode('ascii'))
    return files, revision, version

def exercise(base):
    station.verify()
    exe = base / 'portable/TieU.Desktop.Tests.exe'
    check(digest(regular(exe)) == os.environ['TIEU_TEST_HASH'], 'test binary mismatch')
    check(regular(exe.with_name('portable.flag')).decode('ascii') == base.name, 'portable flag')
    with exe.with_name('portable.flag').open('rb'):
        pid, process = station.start([exe], safe_env(base))
        try:
            state = win32event.WaitForSingleObject(process, 80000)
            check(state == win32event.WAIT_OBJECT_0, 'WPF timeout')
            check(win32process.GetExitCodeProcess(process) == 0, 'WPF test failed')
            station.verify()
            check(station.user32.CountClipboardFormats() == 0, 'unexpected clipboard data in private station')
        finally:
            process.Close()

def run_panel(base, files, env):
    outer = {**env, 'TIEU_MIGRATION_ID': base.name, 'TIEU_TEST_HASH': files['TieU.Desktop.Tests.exe']}
    p = subprocess.run([sys.executable, '-X', 'utf8', str(HERE / 'run.py'), '--station'], env=outer, timeout=110,
                       stdout=subprocess.PIPE, encoding='utf8')
    if p.returncode:
        print(p.stdout)
        if (base / 'checks.txt').exists():
            print((base / 'checks.txt').read_text('utf8').splitlines()[-4:])
        raise RuntimeError('private test failed')
    return 'interactive clipboard sequence unchanged: True' in p.stdout

def main():
    check(HERE.resolve() == Path(__file__).resolve().parent and LAB.resolve() == LAB, 'run at repository root')
    if sys.argv[1:] == ['--station']:
        token = os.environ['TIEU_MIGRATION_ID']
        check(uuid.UUID(hex=token).hex == token, 'session token')
        base = LAB / token
        check(regular(base / 'isolation.txt').decode('ascii') == token, 'marker')
        station.lab = base / 'signals'
        return station.run(lambda: exercise(base), timeout=95)
    check(not os.environ.get('TIEU_DESKTOP') and sys.argv[1:] in ([], ['--current']), 'unsupported option')
    current = sys.argv[1:] == ['--current']
    import verification
    base = LAB / uuid.uuid4().hex
    base.mkdir(parents=True)
    create(base / 'isolation.txt', base.name.encode('ascii'))
    print('Local run', base.name, flush=True)
    result = dict(hashes=HASHES, components=extract_legacy(base))
    verification.samples(base)
    result['generated'] = legacy(base, 'generate')
    result['edgeCases'] = [legacy(base, shape) for shape in ('oversize', 'fallback')]
    print('Packaged Store', result['generated'], flush=True)
    frozen = verification.prepare(base)
    result['files'], result['revision'], result['version'] = snapshot(base, current)
    result['sequenceUnchanged'] = run_panel(base, result['files'], safe_env(base))
    result['rollback'] = legacy(base, 'rollback')
    result.update(verification.finish(base, frozen, result['version']))
    create(base / 'result.json', (json.dumps(result, ensure_ascii=False, indent=2) + '\n').encode('utf8'))
    print('PASS', result['counts'], 'clipboard sequence unchanged', result['sequenceUnchanged'])

if __name__ == '__main__':
    main()
