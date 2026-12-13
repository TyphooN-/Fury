"""Fury container entrypoint. Never run setup.exe, the updater or a client on the host."""
import contextlib
import hashlib
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import subprocess
import sys
import threading
import time

HERE = Path(__file__).resolve().parent
SETUP_SHA256 = 'a176ffe7712b584aea8fc5fc22676cdb8b8bef27f0b2549cf4535da8c8e32c9e'
# Historical mirror fingerprints, not publisher authentication. See the archive guide.
ZIP_ID = (2_583_059_827, '11959bbfa67c486780558b7bc519f870',
          'ce604c8908667c6a93989cc855d4f69839a960b2')
ZIP_OUTPUT_LIMIT = 3 * 1024**3
PARTS = ('setup.exe', 'setup-1a.bin', 'setup-1b.bin')
GAME = Path('/game')
SCRIPTS = 'GOGame/ScriptFinalRelease'
ARENA = ['/usr/bin/dotnet', 'exec', '/opt/arena/Fury.ArenaServer.dll',
         '--actors', 'all', '--uses', '--basepkg', 'omit', '--script', str(GAME / SCRIPTS)]
CLIENT = ['/usr/bin/wine', './Fury.exe', '127.0.0.1:7777']


def roster():
    rows = {}
    for line in (HERE / 'v35256.tsv').read_text(encoding='ascii').splitlines():
        digest, size, name = line.split('\t')
        if (name in rows or Path(name).is_absolute() or '..' in Path(name).parts
                or not re.fullmatch('[0-9a-f]{32}', digest) or int(size) < 1):
            raise ValueError('Bad launcher manifest.')
        rows[name] = (int(size), digest)
    if len(rows) != 14 or sum(key.endswith('.u') for key in rows) != 11:
        raise ValueError('Incomplete launcher manifest.')
    return rows


def clean_tree(root):
    if root.is_symlink() or not root.is_dir():
        raise ValueError('Expected a game directory, not a link.')
    def fail(exc):
        raise exc
    for parent, dirs, files in os.walk(root, onerror=fail, followlinks=False):
        if len({n.casefold() for n in dirs + files}) != len(dirs) + len(files):
            raise ValueError('Ambiguous case variants in game directory.')
        for name in dirs + files:
            mode = (Path(parent) / name).lstat().st_mode
            if not (stat.S_ISREG(mode) or stat.S_ISDIR(mode)):
                raise ValueError('Only regular game files and directories are accepted, no links or devices.')


def validate(root):
    clean_tree(root)
    for name, (size, want) in roster().items():
        path = root / name
        if not path.is_file() or path.stat().st_size != size:
            raise ValueError(f'Missing or wrong size: {name}. Need a complete Fury build 35256, not the earlier DVD.')
        # Historical Inno file identity, not a trust or authenticity check.
        with path.open('rb') as f:
            got = hashlib.file_digest(f, lambda: hashlib.md5(usedforsecurity=False)).hexdigest()
        if got != want:
            raise ValueError(f'{name} differs from build 35256. Do not mix releases.')
    # Post 8 identifies this client data table. A roster alone is not an installation.
    maps = root / 'GOGame/Content/Export/Client/CMN_GameMaps.bin'
    if not maps.is_file() or maps.stat().st_size == 0:
        raise ValueError('Missing or empty CMN_GameMaps.bin. Supply a full 35256 installation.')
    print('35256 reference match: build marker, client, EL1_Mortem and 11 scripts. Not a full game test.', flush=True)


def check_setup(directory):
    exe = directory / 'setup.exe'
    if not exe.is_file() or exe.stat().st_size != 799696:
        raise ValueError('Not the recognized 35256 installer. Earlier discs need a separate verified update; none is bundled.')
    with exe.open('rb') as f:
        if hashlib.file_digest(f, 'sha256').hexdigest() != SETUP_SHA256:
            raise ValueError('Unrecognized setup.exe; expected the 35256 installer.')
    for part in PARTS[1:]:
        f = directory / part
        if not f.is_file() or f.stat().st_size == 0:
            raise ValueError('Missing or empty: ' + part)


def disc_files(disc, stage):
    # No mounts or general archive extraction. Only stream exact root members.
    listing = subprocess.check_output(['bsdtar', '-tf', disc], text=True, errors='replace')
    for part in PARTS:
        matches = [p for p in listing.splitlines() if p.lower() in (part, './' + part)]
        if len(matches) != 1:
            raise ValueError(f'Expected exactly one {part} at the root of the ISO.')
        with (stage / part).open('xb') as f:
            subprocess.run(['bsdtar', '-xOf', disc, '--', matches[0]], stdout=f, check=True)


def zip_files(archive, stage):
    import zipfile
    size, md5, sha1 = ZIP_ID
    with archive.open('rb') as src:
        if os.fstat(src.fileno()).st_size != size:
            raise ValueError('Wrong size for the listed Fury client ZIP.')
        sums = hashlib.md5(usedforsecurity=False), hashlib.sha1(usedforsecurity=False)
        for block in iter(lambda: src.read(1024 * 1024), b''):
            for digest in sums:
                digest.update(block)
        if tuple(d.hexdigest() for d in sums) != (md5, sha1):
            raise ValueError('ZIP differs from the archived 35256 listing. Do not mix builds.')
        src.seek(0)
        try:
            with zipfile.ZipFile(src) as z:
                entries = z.infolist()
                names = [e.orig_filename.lower() for e in entries]
                if sorted(names) != sorted(PARTS):
                    raise ValueError('Expected only the three 35256 installer files at the ZIP root.')
                if sum(e.file_size for e in entries) > ZIP_OUTPUT_LIMIT:
                    raise ValueError('ZIP exceeds the staging limit.')
                for e in entries:
                    kind = stat.S_IFMT(e.external_attr >> 16)
                    if (not e.file_size or e.flag_bits & 1 or kind not in (0, stat.S_IFREG)
                            or e.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)):
                        raise ValueError('Unsupported ZIP member. Expected plain installer files.')
                for e, name in zip(entries, names):
                    # Copy to fixed names only. Reading to EOF also checks each member CRC.
                    with z.open(e) as inp, (stage / name).open('xb') as out:
                        shutil.copyfileobj(inp, out, 1024 * 1024)
                        if out.tell() != e.file_size:
                            raise ValueError('Incomplete ZIP member.')
        except (zipfile.BadZipFile, NotImplementedError) as exc:
            raise ValueError('Could not read the installer ZIP.') from exc


def extract_setup(exe, output):
    # Test mode alone does not write files. Do not extract after a failed test.
    common = ['--silent', '--exclude-temp', '--', exe]
    subprocess.run(['innoextract', '--test', *common], check=True)
    subprocess.run(['innoextract', '--extract', '--output-dir', output, *common], check=True)


def install(output, source=Path('/input')):
    app = output / 'app'
    if source.is_dir():
        validate(source)
        shutil.copytree(source, app, symlinks=True, copy_function=shutil.copyfile)
    else:
        setup = Path('/setup')
        archive, disc = Path('/client.zip'), Path('/disc.iso')
        if archive.is_file() or disc.is_file():
            setup = output / 'slices'
            setup.mkdir()
            if archive.is_file():
                zip_files(archive, setup)
            else:
                disc_files(disc, setup)
        check_setup(setup)
        extract_setup(setup / 'setup.exe', output)
    validate(app)


def ready(lines):
    listening = packages = actors = False
    for line in lines:
        if 'staying control-channel only' in line or '!! failed' in line:
            raise ValueError('Server could not load the game scripts; client not started.')
        if 'listening on udp://127.0.0.1:7777' in line:
            listening = True
        if 'USES lines built (11, ' in line:
            packages = True
        if 'actor set: ' in line:
            actors = all(key + ':' in line for key in ('GRI', 'PRI', 'PC', 'Pawn'))
        if 'script set ready in ' in line:
            if not (listening and packages and actors):
                raise ValueError('Incomplete server startup; client not started.')
            return
    raise ValueError('Arena stopped before it was ready.')


@contextlib.contextmanager
def managed(args, **kw):
    with subprocess.Popen(args, stdin=subprocess.DEVNULL, **kw) as proc:
        try:
            yield proc
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=4)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()


def session(game, server, client, timeout=90, display=None):
    done = threading.Event()
    problems = []
    with managed(server, cwd=HERE, stdout=subprocess.PIPE,
                 stderr=subprocess.STDOUT, text=True, errors='replace') as host:
        def watch():
            try:
                ready(iter(host.stdout))
            except Exception as exc:
                problems.append(exc)
            finally:
                done.set()
            # Consume output after readiness so the server cannot block on a full pipe.
            for _ in host.stdout:
                pass
        reader = threading.Thread(target=watch, daemon=True)
        reader.start()
        if not done.wait(timeout):
            raise ValueError('Arena startup timed out; client not started.')
        if problems:
            raise problems[0]
        if host.poll() is not None:
            raise ValueError('Arena stopped before launching the client.')
        print('Local arena ready. Starting Wine. Pull the camera back and try WASD.', flush=True)
        with managed(client, cwd=game / 'Binaries') as wine:
            while True:
                try:
                    return wine.wait(timeout=0.25)
                except subprocess.TimeoutExpired:
                    if host.poll() is not None or (display is not None and display.poll() is not None):
                        raise ValueError('Arena or display closed while the client was running.')


def play():
    if not Path('/display').is_socket():
        raise ValueError('Private display socket is missing; client not started.')
    validate(GAME)
    home = Path('/tmp/fury')
    home.mkdir(mode=0o700)
    os.environ.update(HOME=str(home), XDG_RUNTIME_DIR=str(home), DISPLAY=':42',
                      WINEPREFIX=str(home / 'wine'), LIBGL_ALWAYS_SOFTWARE='1',
                      WAYLAND_DISPLAY='/display', WINEDEBUG='-all',
                      WINEDLLOVERRIDES='winemenubuilder.exe,mscoree,mshtml=')
    with managed(['Xwayland', ':42', '-geometry', '1280x720', '-shm', '-nolisten', 'tcp', '-noreset']) as x:
        os.environ.pop('WAYLAND_DISPLAY')
        until = time.monotonic() + 20
        while not Path('/tmp/.X11-unix/X42').is_socket():
            if x.poll() is not None or time.monotonic() > until:
                raise ValueError('Private Xwayland display did not start.')
            time.sleep(.05)
        return session(GAME, ARENA, CLIENT, display=x)


def main():
    if not Path('/run/.containerenv').is_file() or os.geteuid() == 0:
        raise ValueError('Use fury.sh with local rootless Podman, not this internal helper.')
    if set(os.listdir('/sys/class/net')) != {'lo'}:
        raise ValueError('Offline container required. Stopping before reading any game files.')
    os.environ.clear()
    os.environ.update(PATH='/usr/bin:/bin', LANG='C.UTF-8', HOME='/tmp', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    os.umask(0o077)
    if sys.argv[1:] == ['install']:
        install(Path('/output'))
    elif sys.argv[1:] == ['check']:
        validate(GAME)
    elif sys.argv[1:] == ['play']:
        return play()
    else:
        raise ValueError('Expected install, check or play.')
    return 0


if __name__ == '__main__':
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
    try:
        sys.exit(main())
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        sys.exit(f'Fury: {exc}')