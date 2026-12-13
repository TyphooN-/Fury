"""Media-free regression tests. No container, game, network or real display."""
import hashlib
import importlib.util
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
REFERENCE = ROOT / 'vendor' / 'fury-server-re'


def load(name):
    spec = importlib.util.spec_from_file_location(name, HERE / (name + '.py'))
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class TestLauncher(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix='test fury ')
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)

    def test_identify_without_media(self):
        p = subprocess.run([ROOT / 'fury.sh', 'identify'], cwd=self.root,
                           env={'HOME': str(self.root), 'XDG_DATA_HOME': 'relative',
                                'PATH': '/usr/bin:/bin'}, capture_output=True, text=True)
        self.assertEqual(p.returncode, 0, p.stderr)
        self.assertEqual(p.stderr, '')
        self.assertFalse(list(self.root.iterdir()))
        for name in ('FuryClientSetup35256.zip', 'offline_32878_to_35256.exe',
                     'offline_34974_to_35256.exe', 'setup-1a.bin', 'setup-1b.bin'):
            self.assertIn(name, p.stdout)
        self.assertIn('2,583,059,827', p.stdout)
        self.assertIn('not checked', p.stdout.lower())

    def test_identify_one_file_private_cli(self):
        private = self.root / 'private filename.zip'
        private.write_bytes(b'not a known size')
        link = self.root / 'shortcut'
        link.symlink_to(private)
        fifo = self.root / 'stream'
        os.mkfifo(fifo)
        before = set(self.root.iterdir())
        for path, status, message in [(private, 1, 'No listed size'),
                                      (link, 2, 'Cannot check'), (self.root, 2, 'Cannot check'),
                                      (fifo, 2, 'Cannot check'),
                                      (self.root / 'absent', 2, 'Cannot check')]:
            with self.subTest(path=path.name):
                p = subprocess.run([ROOT / 'fury.sh', 'identify', path], cwd=self.root,
                                   env={'HOME': str(self.root), 'XDG_DATA_HOME': 'relative',
                                        'PATH': '/usr/bin:/bin'}, timeout=5,
                                   capture_output=True, text=True)
                self.assertEqual(p.returncode, status, p.stderr)
                self.assertIn(message, p.stdout)
                self.assertFalse(p.stderr)
                self.assertNotIn(str(self.root), p.stdout)
                self.assertNotIn('private filename', p.stdout)
        self.assertEqual(before, set(self.root.iterdir()))

    def test_identify_renamed_file_needs_every_digest(self):
        h = load('launcher')
        import io
        data = b'archive test'
        f = self.root / 'private filename'
        f.write_bytes(data)
        digests = {a: hashlib.new(a, data, usedforsecurity=False).hexdigest()
                   for a in ('md5', 'sha1')}
        for changed in ['md5', 'sha1', None]:
            want = digests.copy()
            if changed:
                want[changed] = '0' * len(want[changed])
            table = {len(data): ('offline_32878_to_35256.exe', want)}
            out = io.StringIO()
            with patch.object(h, 'CATALOGUE', table), patch.object(sys, 'stdout', out), \
                    patch.object(h.subprocess, 'run', side_effect=AssertionError('external process')):
                status = h.identify(f)
            self.assertEqual(status, int(bool(changed)))
            if changed:
                self.assertIn('Digest mismatch', out.getvalue())
            else:
                self.assertIn('offline_32878_to_35256.exe', out.getvalue())
                self.assertIn('base', out.getvalue())
            self.assertNotIn(f.name, out.getvalue())
            self.assertEqual(f.read_bytes(), data)

    def test_identify_rejects_file_changed_during_read(self):
        h = load('launcher')
        import io
        f = self.root / 'stand-in'
        f.write_bytes(b'abc')
        ref = {3: ('setup.exe', {'sha256': hashlib.sha256(b'abc').hexdigest()})}
        real = os.fstat
        calls = []
        def changed(fd):
            calls.append(fd)
            if len(calls) == 2:
                f.write_bytes(b'abcd')
            return real(fd)
        out = io.StringIO()
        with patch.object(h, 'CATALOGUE', ref), patch.object(sys, 'stdout', out), \
                patch.object(h.os, 'fstat', side_effect=changed):
            self.assertEqual(h.identify(f), 2)
        self.assertGreaterEqual(len(calls), 2)
        self.assertNotIn('match', out.getvalue().lower())

    def test_archive_guide_matches_runtime(self):
        h, g = load('launcher'), load('arena')
        rows = [line.split('|') for line in (ROOT / 'docs/fury-35256-identification.md').read_text().splitlines()
                if line.startswith('| `') and '[AusGamers]' in line]
        self.assertEqual(len(rows), 3)
        for row in rows:
            name, size, md5, sha1 = [item.strip(' `') for item in row[1:5]]
            self.assertEqual(h.CATALOGUE[int(size.replace(',', ''))], (name, {'md5': md5, 'sha1': sha1}))
        size, md5, sha1 = g.ZIP_ID
        self.assertEqual(h.CATALOGUE[size], ('FuryClientSetup35256.zip', {'md5': md5, 'sha1': sha1}))
        self.assertEqual(h.CATALOGUE[799696], ('setup.exe', {'sha256': g.SETUP_SHA256}))

    def test_checksums_gnu_reader(self):
        # A copied, unmodified launcher and reference work outside a checkout.
        home = self.root / 'test home'
        repo = home / 'repo with spaces'
        (repo / 'linux').mkdir(parents=True)
        for name in ('fury.sh', 'linux/launcher.py', 'linux/v35256.tsv'):
            shutil.copy(ROOT / name, repo / name)
        env = {'HOME': str(home), 'PATH': '/usr/bin:/bin'}
        def cmd(*args):
            return subprocess.run([repo / 'fury.sh', *args], cwd=home, env=env,
                                  text=True, capture_output=True, check=True).stdout
        self.assertIn('FuryClientSetup35256.zip', cmd('identify'))
        rows = cmd('checksums').splitlines()
        self.assertEqual(len(rows), 14)
        self.assertEqual(rows[0], '94d9c9433c73d597bd7024859ef140b6 *Binaries/buildversion.txt')
        marker = home / 'Binaries/buildversion.txt'
        marker.parent.mkdir()
        for data, rc in [(b'35256\r\n', 0), (b'32878\r\n', 1)]:
            marker.write_bytes(data)
            p = subprocess.run(['md5sum', '--check', '--strict', '--status', '-'],
                               cwd=home, input=rows[0] + '\n', capture_output=True, text=True)
            self.assertEqual((p.returncode, p.stdout, p.stderr), (rc, '', ''))

    def test_identify_known_size_wrong_bytes(self):
        src = self.root / 'private name.exe'
        with src.open('xb') as f:
            f.truncate(799696)
        p = subprocess.run([ROOT / 'fury.sh', 'identify', src], cwd=self.root,
                           capture_output=True, text=True, timeout=5)
        self.assertEqual(p.returncode, 1, p.stderr)
        self.assertIn('Digest mismatch', p.stdout)
        self.assertNotIn(src.name, p.stdout + p.stderr)
        self.assertEqual(src.stat().st_size, 799696)

    def test_checksums_from_anywhere(self):
        # Even a broken data directory must be irrelevant; no install or tool lookup.
        p = subprocess.run([ROOT / 'fury.sh', 'checksums'], cwd=self.root,
                           env={'HOME': str(self.root), 'XDG_DATA_HOME': 'relative',
                                'PATH': '/usr/bin:/bin'}, capture_output=True, text=True)
        self.assertEqual(p.returncode, 0, p.stderr)
        self.assertEqual(p.stderr, '')
        self.assertFalse(list(self.root.iterdir()))
        expected = ''.join(f'{md5} *{name}\n' for name, (_, md5) in load('arena').roster().items())
        self.assertEqual(p.stdout, expected)

    def test_checksums_rejects_changed_reference(self):
        folder = self.root / 'linux'
        folder.mkdir()
        for name in ('launcher.py', 'v35256.tsv'):
            shutil.copyfile(HERE / name, folder / name)
        manifest = folder / 'v35256.tsv'
        manifest.write_bytes(manifest.read_bytes().replace(b'Binaries/Fury.exe', b'../other'))
        p = subprocess.run([sys.executable, '-I', '-B', '-S', folder / 'launcher.py', 'checksums'],
                           cwd=self.root, capture_output=True, text=True)
        self.assertNotEqual(p.returncode, 0)
        self.assertIn('reference', p.stderr.lower())
        self.assertEqual(p.stdout, '')

    def test_help_outside_repo(self):
        p = subprocess.run(['/bin/sh', ROOT / 'fury.sh', '--help'], cwd=self.root,
                           capture_output=True, text=True)
        self.assertIn('35256', p.stdout, p.stderr)
        self.assertEqual(p.returncode, 0)
        self.assertFalse(list(self.root.iterdir()))

    def test_recipe_inputs(self):
        h = load('launcher')
        dest = self.root / 'context'
        dest.mkdir()
        h.context(dest)
        paths = [str(f.relative_to(dest)) for f in dest.rglob('*') if f.is_file()]
        self.assertIn('server/src/Fury.ArenaServer/Program.cs', paths)
        self.assertEqual({Path(p).suffix for p in paths}, {'', '.cs', '.csproj', '.py', '.tsv', '.patch'})
        self.assertFalse(any('bin/' in p or 'obj/' in p or 'rust' in p for p in paths))
        recipe = (dest / 'Containerfile').read_text()
        # UELIB_COMMIT in upstream ecfe82a6's .github/workflows/ci.yml.
        pin = 'dab9a3be1875d09450c021f8ecc06f5f65a56242'
        self.assertIn('ARG UELIB_COMMIT=' + pin, recipe.splitlines())
        self.assertTrue((REFERENCE / 'LICENSE').is_file())
        for path in paths:
            if path.startswith('server/'):
                self.assertEqual((dest / path).read_bytes(), (REFERENCE / path).read_bytes())

    def test_selected_mounts(self):
        h = load('launcher')
        disc = self.root / 'Original Disc.iso'
        disc.touch()
        mounts = h.media_mounts(disc)
        self.assertEqual(mounts, [(disc, '/disc.iso', 'ro')])
        for name in ('setup.exe', 'setup-1a.bin', 'setup-1b.bin', 'unrelated'):
            (self.root / name).touch()
        mounts = h.media_mounts(self.root / 'setup.exe')
        self.assertEqual({f.name for f, _, _ in mounts}, {'setup.exe', 'setup-1a.bin', 'setup-1b.bin'})
        self.assertTrue(all(flag == 'ro' for _, _, flag in mounts))
        (self.root / 'setup-1b.bin').unlink()
        with self.assertRaisesRegex(ValueError, 'setup-1b.bin'):
            h.media_mounts(self.root / 'setup.exe')

    def test_offline_container(self):
        h = load('launcher')
        cmd = h.run_args('sha256:' + 'a' * 64, 'play', [(self.root, '/game', 'O')])
        for opt in ('--network=none', '--pull=never', '--cap-drop=ALL', '--read-only',
                    '--security-opt=no-new-privileges', '--userns=keep-id', '--http-proxy=false'):
            self.assertIn(opt, cmd)
        self.assertIn(str(self.root) + ':/game:O', cmd)
        self.assertNotIn('--privileged', cmd)
        self.assertNotIn('--env-host', cmd)
        with self.assertRaises(ValueError):
            h.run_args('latest', 'play', [])
        with self.assertRaises(ValueError):
            h.run_args('a' * 64, 'play', [(self.root / 'evil:part', '/game', 'O')])

    def test_install_transaction(self):
        h = load('launcher')
        source = self.root / 'owned copy'
        (source / 'Binaries').mkdir(parents=True)
        (source / 'GOGame').mkdir()
        state = self.root / 'state'
        state.mkdir()
        def container(image, action, mounts):
            self.assertEqual(action, 'install')
            self.assertIn((source, '/input', 'ro'), mounts)
            out = next(path for path, name, mode in mounts if name == '/output' and mode == 'rw')
            (out / 'app').mkdir()
            (out / 'app' / 'sentinel').touch()
        with patch.object(h, 'run', side_effect=ValueError('bad version')):
            with self.assertRaisesRegex(ValueError, 'bad version'):
                h.install(state, 'image', source)
        self.assertFalse(list(state.iterdir()))
        with patch.object(h, 'run', side_effect=container):
            h.install(state, 'image', source)
            self.assertTrue((state / 'client/sentinel').exists())
            with self.assertRaisesRegex(ValueError, 'already'):
                h.install(state, 'image', source)
        self.assertEqual(sorted(p.name for p in source.iterdir()), ['Binaries', 'GOGame'])

    def test_manifest_and_failure(self):
        g = load('arena')
        rules = g.roster()
        self.assertEqual(len(rules), 14)
        self.assertIn('GOGame/Content/Maps/EL1_Mortem.fmap', rules)
        self.assertEqual(sum(k.endswith('.u') for k in rules), 11)
        self.assertNotIn('GOGame/Content/Maps/EL2_Mortem.fmap', rules)
        self.fixture(g)
        g.validate(self.root)
        target = self.root / 'GOGame/Content/Maps/EL1_Mortem.fmap'
        target.write_bytes(b'X' * target.stat().st_size)
        with self.assertRaisesRegex(ValueError, 'EL1_Mortem'):
            g.validate(self.root)
        (self.root / 'Binaries/buildversion.txt').write_bytes(b'32878\r\n')
        with self.assertRaisesRegex(ValueError, '35256'):
            g.validate(self.root)

    def fixture(self, g):
        fake = {}
        for name in g.roster():
            f = self.root / name
            f.parent.mkdir(parents=True, exist_ok=True)
            data = b'35256\r\n' if name.endswith('.txt') else name.encode()
            f.write_bytes(data)
            fake[name] = (len(data), hashlib.md5(data, usedforsecurity=False).hexdigest())
        table = self.root / 'GOGame/Content/Export/Client/CMN_GameMaps.bin'
        table.parent.mkdir(parents=True)
        table.write_bytes(b'synthetic map data')
        g.roster = lambda: fake

    def test_reference_only_tree_is_not_an_install(self):
        g = load('arena')
        self.fixture(g)
        maps = self.root / 'GOGame/Content/Export/Client/CMN_GameMaps.bin'
        maps.unlink()
        with self.assertRaisesRegex(ValueError, 'CMN_GameMaps'):
            g.validate(self.root)
        maps.touch()
        with self.assertRaisesRegex(ValueError, 'CMN_GameMaps'):
            g.validate(self.root)

    def test_unexpected_interface_stops_before_any_game_access(self):
        g = load('arena')
        with (patch.object(g.Path, 'is_file', return_value=True),
              patch.object(g.os, 'geteuid', return_value=1000),
              patch.object(g.os, 'listdir', return_value=['lo', 'other']),
              patch.object(g, 'play', side_effect=AssertionError('play should not run')),
              patch.object(g.sys, 'argv', ['arena.py', 'play']),
              patch.dict(g.os.environ)):
            with self.assertRaisesRegex(ValueError, 'Offline container'):
                g.main()

    def test_private_socket_required_before_play(self):
        g = load('arena')
        with (patch.object(g.Path, 'is_socket', return_value=False),
              patch.object(g, 'validate', side_effect=AssertionError('read media before display check'))):
            with self.assertRaisesRegex(ValueError, 'display'):
                g.play()

    def test_links_rejected(self):
        g = load('arena')
        self.fixture(g)
        unsafe = self.root / 'Binaries' / 'link'
        unsafe.symlink_to('Fury.exe')
        with self.assertRaisesRegex(ValueError, 'link|regular'):
            g.validate(self.root)

    @unittest.skipUnless(shutil.which('bsdtar'), 'requires bsdtar')
    def make_zip(self, names, *, size_pad=0):
        import zipfile
        archive = self.root / 'FuryClientSetup35256.zip'
        with zipfile.ZipFile(archive, 'w', compression=zipfile.ZIP_DEFLATED) as z:
            for name in names:
                z.writestr(name, name.encode() + b' ' * size_pad)
        data = archive.read_bytes()
        return archive, (len(data), hashlib.md5(data, usedforsecurity=False).hexdigest(),
                         hashlib.sha1(data, usedforsecurity=False).hexdigest())

    def test_zip_mount_and_size(self):
        h = load('launcher')
        g = load('arena')
        archive, _ = self.make_zip(g.PARTS)
        self.assertEqual(h.media_mounts(archive), [(archive, '/client.zip', 'ro')])
        self.assertEqual(h.ZIP_BYTES, g.ZIP_ID[0])
        with patch.object(sys, 'argv', ['fury.sh', 'install', str(archive)]), \
                patch.dict(os.environ, XDG_DATA_HOME=str(self.root / 'data')), \
                patch.object(h, 'image_for', side_effect=AssertionError('unexpected build')):
            with self.assertRaisesRegex(ValueError, 'ZIP'):
                h.main()
        self.assertFalse((self.root / 'data').exists())

    def test_zip_only_stages_exact_three_members(self):
        g = load('arena')
        names = ('Setup.EXE', 'setup-1A.bin', 'SETUP-1B.BIN')
        archive, g.ZIP_ID = self.make_zip(names)
        stage = self.root / 'slices'
        stage.mkdir()
        g.zip_files(archive, stage)
        self.assertEqual(sorted(p.name for p in stage.iterdir()), sorted(g.PARTS))
        for name in names:
            self.assertEqual((stage / name.lower()).read_bytes(), name.encode())
        with self.assertRaisesRegex(ValueError, '35256'):
            g.check_setup(stage)

    def test_zip_requires_both_digests_and_size(self):
        g = load('arena')
        archive, (size, md5, sha1) = self.make_zip(g.PARTS)
        stage = self.root / 'slices'
        stage.mkdir()
        for g.ZIP_ID in [(size + 1, md5, sha1), (size, '0' * 32, sha1), (size, md5, '0' * 40)]:
            with self.assertRaisesRegex(ValueError, 'ZIP'):
                g.zip_files(archive, stage)
            self.assertFalse(list(stage.iterdir()))

    def test_zip_requires_exact_layout(self):
        g = load('arena')
        stage = self.root / 'slices'
        stage.mkdir()
        for names in [g.PARTS[:2], g.PARTS + ('extra',), g.PARTS[:2] + ('SETUP.EXE',),
                      g.PARTS[:2] + ('../setup-1b.bin',), ('nested/setup.exe',) + g.PARTS[1:]]:
            archive, g.ZIP_ID = self.make_zip(names)
            with self.assertRaisesRegex(ValueError, 'ZIP'):
                g.zip_files(archive, stage)
            self.assertFalse(list(stage.iterdir()))
        archive, g.ZIP_ID = self.make_zip(g.PARTS, size_pad=1000)
        with patch.object(g, 'ZIP_OUTPUT_LIMIT', 500):
            with self.assertRaisesRegex(ValueError, 'ZIP'):
                g.zip_files(archive, stage)
        self.assertFalse(list(stage.iterdir()))

    def test_inno_verification_before_extraction(self):
        g = load('arena')
        setup = self.root / 'setup.exe'
        with patch.object(g.subprocess, 'run') as run:
            g.extract_setup(setup, self.root)
            first, second = run.call_args_list
            self.assertIn('--test', first.args[0])
            self.assertNotIn('--extract', first.args[0])
            self.assertIn('--extract', second.args[0])
            self.assertNotIn('--test', second.args[0])
            for call in (first, second):
                self.assertEqual(call.args[0][0], 'innoextract')
                self.assertEqual(call.args[0][-1], setup)
                self.assertTrue(call.kwargs['check'])
        with patch.object(g.subprocess, 'run', side_effect=subprocess.CalledProcessError(1, 'innoextract')) as run:
            with self.assertRaises(subprocess.CalledProcessError):
                g.extract_setup(setup, self.root)
            run.assert_called_once()

    def test_iso_without_executing_setup(self):
        g = load('arena')
        stage = self.root / 'output'
        stage.mkdir()
        names = ('setup.exe', 'setup-1a.bin', 'setup-1b.bin')
        for f in names + ('unrelated',):
            (self.root / f).write_bytes(f.encode())
        subprocess.run(['bsdtar', '--format', 'iso9660', '-cf', 'demo.iso', *names, 'unrelated'],
                       cwd=self.root, check=True)
        g.disc_files(self.root / 'demo.iso', stage)
        self.assertEqual(sorted(x.name for x in stage.iterdir()), sorted(names))
        for name in names:
            self.assertEqual((stage / name).read_bytes(), name.encode())
        with self.assertRaisesRegex(ValueError, '35256'):
            g.check_setup(stage)

    def test_ready_is_not_just_a_socket(self):
        g = load('arena')
        out = ['listening on udp://127.0.0.1:7777', 'USES lines built (11, order Core,Engine)',
               'actor set: GRI:g -> PRI:p -> PC:c -> Pawn:a', 'script set ready in 34 ms']
        for lines in (out[:1], out[1:], out[:2]+out[3:], out[:-1],
                      [s.replace('11,', '10,') for s in out],
                      [s.replace('Pawn:', 'Other:') for s in out],
                      ['!! failed to build the script set: down — staying control-channel only']):
            with self.assertRaises(ValueError):
                g.ready(iter(lines))
        g.ready(iter('[08:00:00.123] ' + line for line in out))

    def test_copy_without_external_programs(self):
        g = load('arena')
        src = self.root / 'original'
        src.mkdir()
        old = self.root
        self.root = src
        self.fixture(g)
        self.root = old
        out = self.root / 'stage'
        out.mkdir()
        with patch.object(g.subprocess, 'run', side_effect=AssertionError('external command')):
            g.install(out, source=src)
        g.validate(out / 'app')
        target = out / 'app/Binaries/Fury.exe'
        self.assertFalse(target.samefile(src / 'Binaries/Fury.exe'))
        self.assertEqual(target.read_bytes(), (src / 'Binaries/Fury.exe').read_bytes())

    def test_early_disc_rejected_before_large_slices(self):
        g = load('arena')
        (self.root / 'setup.exe').write_bytes(b'not the expected setup program')
        with self.assertRaisesRegex(ValueError, '35256'):
            g.check_setup(self.root)

    def test_no_networked_runtime_on_missing_image(self):
        h = load('launcher')
        with patch.object(h.subprocess, 'run', side_effect=AssertionError('external command')):
            with self.assertRaisesRegex(ValueError, 'build'):
                h.image_for(self.root)
        self.assertFalse(list(self.root.iterdir()))

    def test_runtime_manifest_agrees_with_sources(self):
        g = load('arena')
        roster = list(g.roster())
        text = (REFERENCE / 'server/src/Fury.Packages/ScriptPackageSet.cs').read_text()
        order = text.split('DefaultOrder =', 1)[1].split('};', 1)[0]
        expected = [name + '.u' for name in order.split('"')[1::2]]
        self.assertEqual([Path(k).name for k in roster if k.endswith('.u')], expected)
        self.assertEqual(g.CLIENT[-1], '127.0.0.1:7777')
        self.assertEqual(g.ARENA[3:], ['--actors', 'all', '--uses', '--basepkg', 'omit', '--script',
                                       '/game/GOGame/ScriptFinalRelease'])
        self.assertTrue(g.CLIENT[1].endswith('/Fury.exe'))

    def test_retains_game_when_build_missing(self):
        user = self.root / 'test user'
        target = user / 'fury-arena/client'
        target.mkdir(parents=True, mode=0o700)
        target.parent.chmod(0o700)
        (target / 'untouched').touch()
        env = dict(os.environ, XDG_DATA_HOME=str(user))
        p = subprocess.run([ROOT / 'fury.sh', 'install', 'missing.iso'], env=env, cwd=self.root,
                           text=True, capture_output=True)
        self.assertNotEqual(0, p.returncode)
        self.assertIn('already installed', p.stderr.lower())
        self.assertTrue((target / 'untouched').exists())

    def test_case_collision(self):
        g = load('arena')
        self.fixture(g)
        (self.root / 'Binaries/FURY.exe').touch()
        with self.assertRaisesRegex(ValueError, 'case|ambiguous'):
            g.validate(self.root)

    def test_supervision(self):
        g = load('arena')
        # Stand-ins never open a socket, invoke Wine, or load any client files.
        self.fixture(g)
        server = """import time
print('listening on udp://127.0.0.1:7777')
print('USES lines built (11, order Core,Engine)')
print('actor set: GRI:g -> PRI:p -> PC:c -> Pawn:a')
print('script set ready in 4 ms', flush=True)
time.sleep(20)"""
        py = [sys.executable, '-I', '-B', '-S', '-c']
        client = 'from pathlib import Path;assert Path.cwd().name=="Binaries";raise SystemExit(7)'
        self.assertEqual(g.session(self.root, py + [server], py + [client], timeout=3), 7)
        with self.assertRaisesRegex(ValueError, 'ready|stopped|startup'):
            g.session(self.root, py + ['print("listening")'], py + [client], timeout=3)
        with self.assertRaisesRegex(ValueError, 'time|startup'):
            g.session(self.root, py + ['import time;time.sleep(20)'], py + [client], timeout=0.15)


if __name__ == '__main__':
    unittest.main()
