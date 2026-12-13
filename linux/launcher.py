"""Host side of the experimental Fury 35256 launcher. Standard library only."""
import argparse
import contextlib
import fcntl
import hashlib
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import sys
import tempfile
import time

HERE = Path(__file__).resolve().parent
REFERENCE = HERE.parent / 'vendor' / 'fury-server-re'
PODMAN = ['podman', '--remote=false']
SETUP = ('setup.exe', 'setup-1a.bin', 'setup-1b.bin')
ZIP_BYTES = 2_583_059_827
# Catalogue values for comparison only. The client ZIP is checked again offline.
CATALOGUE = {
    ZIP_BYTES: ('FuryClientSetup35256.zip',
        {'md5': '11959bbfa67c486780558b7bc519f870', 'sha1': 'ce604c8908667c6a93989cc855d4f69839a960b2'}),
    181_420_550: ('offline_32878_to_35256.exe',
        {'md5': 'ef741930640f29eeb05692edb440eb56', 'sha1': 'a9bfbba0085e6c122a21b373d6bb869ce9a8e0c5'}),
    22_097_599: ('offline_34974_to_35256.exe',
        {'md5': 'fcef2d9364e42c3d6af5078bfcb418a1', 'sha1': 'e5f57676ef65dca633a7c2d2e54d9625bb8017c9'}),
    799_696: ('setup.exe', {'sha256': 'a176ffe7712b584aea8fc5fc22676cdb8b8bef27f0b2549cf4535da8c8e32c9e'}),
}
ARCH = 'sudo pacman -S --needed python podman weston'


def context(dest):
    # Never use a checkout or the user's home as the image build context.
    files = [(HERE / f, f) for f in ('arena.py', 'Containerfile', 'v35256.tsv')]
    pin = REFERENCE / 'research/phase2/uelib-fury-build35256.patch'
    files.append((pin, pin.name))
    for project in ('Fury.Net', 'Fury.Packages', 'Fury.ArenaServer'):
        d = REFERENCE / 'server/src' / project
        for f in [d / (project + '.csproj'), *sorted(d.glob('*.cs'))]:
            files.append((f, str(f.relative_to(REFERENCE))))
    digest = hashlib.sha256()
    for src, name in files:
        if src.resolve(strict=True) != src or not src.is_file():
            raise ValueError('Not a regular build input: ' + name)
        path = dest / name
        path.parent.mkdir(parents=True, exist_ok=True)
        data = src.read_bytes()
        path.write_bytes(data)
        digest.update(name.encode() + b'\0' + hashlib.sha256(data).digest())
    return digest.hexdigest()


def valid_id(image):
    if not re.fullmatch(r'(?:sha256:)?[0-9a-f]{64}', image):
        raise ValueError('Invalid image ID. Rebuild with fury.sh build.')
    return image.removeprefix('sha256:')


def image_for(state, build=False, force=False):
    receipt = state / 'image'
    with tempfile.TemporaryDirectory(dir=state) as tmp:
        dest = Path(tmp) / 'context'
        dest.mkdir()
        key = context(dest)
        if receipt.exists() and not force:
            old, image = receipt.read_text().split()
            if old == key:
                image = valid_id(image)
                if subprocess.run(PODMAN + ['image', 'exists', image]).returncode == 0:
                    return image
        if not build:
            raise ValueError('No current local image. Run fury.sh build first (internet required).')
        print('Building Arch + Wine and this checkout’s server. Only this step needs internet.', flush=True)
        iid = Path(tmp) / 'built'
        subprocess.run(PODMAN + ['build', '--http-proxy=false', '--pull=newer',
                                 '--iidfile', str(iid), str(dest)], check=True)
        image = valid_id(iid.read_text().strip())
        iid.write_text(key + ' ' + image + '\n')
        iid.replace(receipt)
        return image


def media_mounts(source):
    src = source.expanduser().resolve(strict=True)
    if src.is_file() and src.suffix.lower() == '.zip':
        return [(src, '/client.zip', 'ro')]
    if src.is_file() and src.suffix.lower() == '.iso':
        return [(src, '/disc.iso', 'ro')]
    if src.is_file() and src.name.lower() == 'setup.exe':
        src = src.parent
    if not src.is_dir():
        raise ValueError('Select setup.exe, a 35256 ZIP, an ISO, or a complete Fury game directory.')
    if all((src / name).is_dir() for name in ('GOGame', 'Binaries')):
        return [(src, '/input', 'ro')]
    files = list(src.iterdir())
    mounts = []
    for name in SETUP:
        matches = [f for f in files if f.name.lower() == name]
        if len(matches) != 1 or matches[0].is_symlink() or not matches[0].is_file():
            raise ValueError(f'Expected exactly one {name} beside the other setup files.')
        mounts.append((matches[0], '/setup/' + name, 'ro'))
    return mounts


def run_args(image, action, mounts):
    args = PODMAN + ['run', '--rm', '--pull=never', '--network=none', '--read-only',
                     '--userns=keep-id', '--http-proxy=false', '--cap-drop=ALL',
                     '--security-opt=no-new-privileges', '--pids-limit=512',
                     '--tmpfs=/tmp:rw,nosuid,nodev,exec,size=3g,mode=1777', '--shm-size=256m']
    for src, target, mode in mounts:
        if any(x in str(src) for x in (':', '\n', '\r', ',')) or not src.is_absolute():
            raise ValueError('Choose an absolute path without colons, commas or line breaks.')
        args.extend(['-v', f'{src}:{target}:{mode}'])
    return args + [valid_id(image), action]


def run(image, action, mounts):
    subprocess.run(run_args(image, action, mounts), stdin=subprocess.DEVNULL, check=True)


def install(state, image, source):
    dest = state / 'client'
    if dest.exists() or dest.is_symlink():
        raise ValueError('A client is already installed. Nothing was overwritten.')
    mounts = media_mounts(source)
    if any(src.is_dir() and (state.is_relative_to(src) or src.is_relative_to(state))
           for src, _, _ in mounts):
        raise ValueError('Keep the input directory separate from the launcher data.')
    with tempfile.TemporaryDirectory(dir=state) as tmp:
        out = Path(tmp)
        run(image, 'install', mounts + [(out, '/output', 'rw')])
        app = out / 'app'
        if app.is_symlink() or not app.is_dir():
            raise ValueError('Installer returned without a game directory.')
        app.rename(dest)
    print(f'Installed a separate copy in {dest}. Run fury.sh play for the local arena.')


def stop(child):
    if child.poll() is None:
        child.terminate()
        try:
            child.wait(timeout=5)
        except subprocess.TimeoutExpired:
            child.kill()
            child.wait()


@contextlib.contextmanager
def display():
    # A separate compositor, not the desktop socket, goes into the container.
    if not os.getenv('WAYLAND_DISPLAY') and not os.getenv('DISPLAY'):
        raise ValueError('Start play from your graphical desktop.')
    rd = Path(os.environ.get('XDG_RUNTIME_DIR', ''))
    if not rd.is_absolute() or not rd.is_dir() or rd.stat().st_uid != os.getuid():
        raise ValueError('A private XDG_RUNTIME_DIR is required.')
    name = 'fury-' + secrets.token_hex(10)
    path = rd / name
    backend = 'wayland' if os.getenv('WAYLAND_DISPLAY') else 'x11'
    args = ['weston', '--no-config', '--backend=' + backend, '--renderer=pixman',
            '--shell=kiosk-shell.so', '--width=1280', '--height=720', '--idle-time=0', '--socket=' + name]
    child = subprocess.Popen(args, stdin=subprocess.DEVNULL)
    try:
        until = time.monotonic() + 15
        while not path.is_socket():
            if child.poll() is not None or time.monotonic() > until:
                raise ValueError('Nested Weston could not start. Check your desktop and Weston installation.')
            time.sleep(0.05)
        yield path
    finally:
        stop(child)


def doctor():
    missing = [x for x in ('podman', 'weston') if not shutil.which(x)]
    print('Fury 35256 | experimental single-player Mortem arena | no game files included')
    print('Host tools:', 'missing ' + ', '.join(missing) if missing else 'found podman and weston')
    if missing:
        print('Arch / Omarchy:', ARCH)
    print('Desktop:', 'Wayland' if os.getenv('WAYLAND_DISPLAY') else 'X11' if os.getenv('DISPLAY') else 'not detected')
    print('This checks host commands only, not media, rootless isolation, Wine or gameplay.')
    return int(bool(missing))


def identify(source=None):
    if source is None:
        print('Fury build 35256 | archive search guide | files not checked')
        for size, (name, _) in CATALOGUE.items():
            print(f'  {name:<30} {size:>13,} bytes')
        print('Full ZIP preferred. Each patch needs its own verified base; do not chain them.')
        print('The installer needs setup-1a.bin and setup-1b.bin alongside setup.exe.')
        print('Compare one file offline: fury.sh identify "/absolute/path/to/a/copy"')
        print('See docs/fury-35256-identification.md for sources and limitations.')
        return 0

    # Do not scan directories, open links/devices, extract, build, or call a runtime.
    def stamp(info):
        return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns)

    try:
        if not source.is_absolute() or '..' in source.parts or source.resolve(strict=True) != source:
            raise ValueError
        prior = source.lstat()
        if not stat.S_ISREG(prior.st_mode):
            raise ValueError
        flags = os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK
        with os.fdopen(os.open(source, flags), 'rb') as f:
            before = os.fstat(f.fileno())
            if stamp(before) != stamp(prior) or not stat.S_ISREG(before.st_mode):
                raise ValueError
            row = CATALOGUE.get(before.st_size)
            if row:
                name, reference = row
                sums = {a: hashlib.new(a, usedforsecurity=False) for a in reference}
                remaining = before.st_size
                while remaining:
                    block = f.read(min(remaining, 1024 * 1024))
                    if not block:
                        raise ValueError
                    for digest in sums.values():
                        digest.update(block)
                    remaining -= len(block)
                if f.read(1):
                    raise ValueError
            if stamp(os.fstat(f.fileno())) != stamp(before) or stamp(source.lstat()) != stamp(before):
                raise ValueError
    except (OSError, RuntimeError, ValueError):
        print('Cannot check. Use an absolute path to one stable, readable regular file without links.')
        return 2
    if not row:
        print('No listed size. This does not rule out different packaging or a loose volume.')
        return 1
    if any(d.hexdigest() != reference[a] for a, d in sums.items()):
        print('Digest mismatch for the listed size. Do not treat this as a verified copy.')
        return 1
    print('Reference match:', name)
    if name == 'setup.exe':
        print('Installer stub only. The two matching .bin volumes are still required.')
    elif name.endswith('.zip'):
        print('Catalogue match only. Contents, authenticity and playability are not verified.')
    else:
        print('Patch only. Its base and applicability still need verification. No patch applied.')
    return 0


def checksums():
    # A holder can compare a copy using md5sum alone. Only emit the reviewed
    # relative paths, never files supplied on the command line or a partial list.
    manifest = HERE / 'v35256.tsv'
    if manifest.is_symlink() or not manifest.is_file():
        raise ValueError('Missing regular build 35256 reference.')
    data = manifest.read_bytes().replace(b'\r\n', b'\n')
    if hashlib.sha256(data).hexdigest() != '0e0c72337ddaa8d7850c2b81a9a6dac33520418b078a8a3e6bd770c717f5677a':
        raise ValueError('Build 35256 reference changed. No checksums exported.')
    rows = (line.split('\t') for line in data.decode('ascii').splitlines())
    sys.stdout.write(''.join(f'{md5} *{name}\n' for md5, _, name in rows))
    return 0


def main():
    parser = argparse.ArgumentParser(prog='fury.sh', description='Fury 35256: experimental local Mortem arena, not the full MMO.',
        epilog='First use: fury.sh install /path/to/setup.exe (or a .zip, .iso or full game directory). '
               'identify lists archive names or compares one file. checksums prints the installed-file '
               'reference list. Build uses the internet; the game runs offline.')
    parser.add_argument('command', nargs='?', choices=['doctor', 'identify', 'checksums', 'build', 'install', 'check', 'play'])
    parser.add_argument('source', nargs='?', type=Path)
    args = parser.parse_args()
    if args.command == 'install' and not args.source:
        parser.error('install needs your own setup.exe, ZIP, ISO or client directory')
    if args.command not in ('install', 'identify') and args.source:
        parser.error('only install and identify accept a path')
    if sys.version_info < (3, 11):
        raise ValueError('Python 3.11 or newer is required.')
    if os.geteuid() == 0:
        raise ValueError('Run as your normal desktop user, not root.')
    if args.command == 'identify':
        return identify(args.source)
    if args.command == 'checksums':
        return checksums()
    if args.command == 'doctor':
        return doctor()
    base = Path(os.getenv('XDG_DATA_HOME') or Path.home() / '.local/share')
    if not base.is_absolute():
        raise ValueError('XDG_DATA_HOME must be absolute.')
    state = base / 'fury-arena'
    game = state / 'client'
    command = args.command or ('play' if game.is_dir() else 'install')
    if command == 'install' and game.exists():
        raise ValueError('Already installed. Run fury.sh check or fury.sh play.')
    if command == 'install' and not args.source:
        print('Fury requires your own build 35256. First install builds a local image online.')
        if not sys.stdin.isatty():
            parser.print_help()
            return 2
        raw = input('Path to setup.exe, ZIP, ISO or game directory (empty to cancel): ').strip()
        if not raw:
            return 0
        args.source = Path(raw)
    if command == 'install':
        mounts = media_mounts(args.source)
        if any(dst == '/client.zip' and path.stat().st_size != ZIP_BYTES for path, dst, _ in mounts):
            raise ValueError('Wrong ZIP size. Expected the listed FuryClientSetup35256.zip (2,583,059,827 bytes).')
        if any(dst == '/setup/setup.exe' and path.stat().st_size != 799696 for path, dst, _ in mounts):
            raise ValueError('This is not the known 35256 setup.exe. No disc upgrade is bundled.')
    if command in ('check', 'play') and (game.is_symlink() or not game.is_dir()):
        raise ValueError('No private client yet. Run fury.sh install /path/to/setup.exe (build 35256).')
    if not shutil.which('podman') or (command == 'play' and not shutil.which('weston')):
        raise ValueError('Missing host tool. On Arch / Omarchy: ' + ARCH)
    os.umask(0o077)
    state.mkdir(parents=True, exist_ok=True, mode=0o700)
    if state.is_symlink() or state.stat().st_uid != os.getuid() or state.stat().st_mode & 0o077:
        raise ValueError('Expected private, user-owned data directory: ' + str(state))
    with contextlib.ExitStack() as stack:
        fd = os.open(state, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        stack.callback(os.close, fd)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise ValueError('Another Fury operation is in progress.') from None
        image = image_for(state, build=command in ('build', 'install'), force=command == 'build')
        if command == 'install':
            install(state, image, args.source)
        elif command == 'play':
            with display() as sock:
                run(image, 'play', [(game, '/game', 'O'), (sock, '/display', 'ro')])
        elif command == 'check':
            run(image, 'check', [(game, '/game', 'ro')])
        else:
            print('Built local runtime:', image[:12])
    return 0


if __name__ == '__main__':
    try:
        sys.exit(main())
    except subprocess.CalledProcessError as exc:
        sys.exit(f'Fury: {exc.cmd[0]} {exc.cmd[2]} failed (exit {exc.returncode}); see message above.')
    except (OSError, ValueError, EOFError) as exc:
        sys.exit(f'Fury: {exc}')
    except KeyboardInterrupt:
        sys.exit(130)
