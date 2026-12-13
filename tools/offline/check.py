"""Fury v35256: Linux offline script-set comparison, standard library only.

--plan: list expected files, lengths, and installer fingerprints; no folder scan.
--check-private-copy: run ONLY inside your separately authorized, local private
copy of GOGame/ScriptFinalRelease. Do not use an original installation. The
folder must be yours (0500 or 0700), with just the 11 named single-link regular
files (0400 or 0444) that you own. Keep this script outside that directory.

A match means agreement with the installer declarations, not proof of origin,
a full build, patch compatibility or a working game. No extraction or execution.
"""
from contextlib import contextmanager
from hashlib import md5, sha256
import json
import os
from pathlib import Path
import re
import stat
import sys

ROWS = [
    {
        "bytes": 195355,
        "installer_md5": "2808e8c88765e85d377ed0191612fa8c",
        "leaf": "Core.u",
        "slot": 0
    },
    {
        "bytes": 2374553,
        "installer_md5": "c6fca508368b98059c2fb760a74ba3dd",
        "leaf": "Engine.u",
        "slot": 1
    },
    {
        "bytes": 2816,
        "installer_md5": "f2127803f78afe13e0bc7012326962a8",
        "leaf": "GameFramework.u",
        "slot": 2
    },
    {
        "bytes": 581606,
        "installer_md5": "a38bbf5a0937291117b28ff6da26d411",
        "leaf": "FuryUI.u",
        "slot": 3
    },
    {
        "bytes": 9594088,
        "installer_md5": "7e592d9c6942bea04834d502904d6b6a",
        "leaf": "GOGame.u",
        "slot": 4
    },
    {
        "bytes": 11452,
        "installer_md5": "ebc295186673281ec4c1d2e266947aee",
        "leaf": "ServerFramework.u",
        "slot": 5
    },
    {
        "bytes": 103834,
        "installer_md5": "023008ec361eb6e9bc56696ec10484f8",
        "leaf": "GOAnim.u",
        "slot": 6
    },
    {
        "bytes": 168202,
        "installer_md5": "5c65f9cf3b7babac5d9be70e1bd1e1b9",
        "leaf": "GOEffect.u",
        "slot": 7
    },
    {
        "bytes": 185194,
        "installer_md5": "f0bc81b5ac0c633c74d120e304ce57e4",
        "leaf": "GOCLI.u",
        "slot": 8
    },
    {
        "bytes": 280662,
        "installer_md5": "dfa1a5350d770516a16bb771306b9660",
        "leaf": "GOGameType.u",
        "slot": 9
    },
    {
        "bytes": 895749,
        "installer_md5": "6f22f9e88bf4095c3225c6d3a5cb3c5a",
        "leaf": "GOAI.u",
        "slot": 10
    }
]
ROSTER_PIN = '790617b740430424d69619c971cecf16bdbcc580a6b0650c818c243c82a04e25'

BLOCK=131072
MAX_BYTES=16*1024*1024


class Refused(ValueError):
    pass


class ContentMismatch(Refused):
    pass


def require(ok,message):
    if not ok:
        raise Refused(message)


def flags(*required):
    result=os.O_RDONLY
    for name in required:
        v=getattr(os,name,None)
        require(type(v) is int and v>0,'missing required Linux open flag: '+name)
        result|=v
    return result


def stamp(s):
    return (s.st_dev,s.st_ino,s.st_mode,s.st_nlink,s.st_uid,s.st_gid,s.st_size,s.st_mtime_ns,s.st_ctime_ns)


@contextmanager
def directory(path):
    p=Path(path)
    require(p.anchor=='/' and str(p)==str(path) and '..' not in p.parts,'nonliteral directory')
    f=flags('O_NOFOLLOW','O_DIRECTORY','O_CLOEXEC')
    fd=os.open('/',f)
    try:
        for n in p.parts[1:]:
            nxt=os.open(n,f,dir_fd=fd)
            old,fd=fd,nxt
            os.close(old)
        yield fd
    finally:
        os.close(fd)


def leaf_stat(fd,name):
    return os.stat(name,dir_fd=fd,follow_symlinks=False)


def manifest_rows(rows):
    require(isinstance(rows,(list,tuple)) and 0<len(rows)<=32,'manifest row census')
    names=set()
    for i,r in enumerate(rows):
        n=r['leaf']; size=r['bytes']; checksum=r['installer_md5']
        require(type(r['slot']) is int and r['slot']==i and isinstance(n,str) and
                re.fullmatch(r'[A-Za-z][A-Za-z0-9]{0,47}\.u',n) is not None and n.casefold() not in names and
                type(size) is int and 0<size<=MAX_BYTES and isinstance(checksum,str) and
                re.fullmatch(r'[0-9a-f]{32}',checksum) is not None,'invalid or aliased manifest row')
        names.add(n.casefold())
    extent=sum(r['bytes'] for r in rows)
    require(extent<=MAX_BYTES,'aggregate package budget')
    return extent


def names_only(fd,seal,expected):
    # A fresh open file description gives each census its own directory cursor.
    scan=os.open('.',flags('O_NOFOLLOW','O_DIRECTORY','O_CLOEXEC','O_NOATIME'),dir_fd=fd)
    try:
        require(stamp(os.fstat(scan))==seal,'stage directory changed before census')
        seen=set()
        with os.scandir(scan) as it:
            for item in it:
                require(item.name in expected and item.name not in seen,'exact stage names required')
                seen.add(item.name)
        require(seen==expected,'exact stage names required')
        require(stamp(os.fstat(scan))==seal,'stage directory changed during census')
    finally:
        os.close(scan)


def preflight(fd,rows):
    states={}
    for r in rows:
        n=r['leaf']
        s=leaf_stat(fd,n)
        require(stat.S_ISREG(s.st_mode),'package type: '+n)
        require(s.st_nlink==1,'package link count: '+n)
        require(s.st_uid==os.geteuid() and stat.S_IMODE(s.st_mode) in (0o400,0o444),'package mode or owner: '+n)
        require(s.st_size==r['bytes'],'package length: '+n)
        states[n]=stamp(s)
    return states


def compare(fd,row,expected_stamp,read_flags):
    name=row['leaf']; amount=row['bytes']
    require(stamp(leaf_stat(fd,name))==expected_stamp,'stage member changed before open: '+name)
    leaf=os.open(name,read_flags,dir_fd=fd)
    try:
        require(stamp(os.fstat(leaf))==expected_stamp,'stage member changed before read: '+name)
        custody=sha256()
        legacy=md5(usedforsecurity=False)
        cursor=0
        while cursor<amount:
            n=min(BLOCK,amount-cursor)
            b=os.pread(leaf,n,cursor)
            require(len(b)==n,'short package read: '+name)
            cursor+=n
            legacy.update(b)
            custody.update(b)
        require(os.pread(leaf,1,cursor)==b'','package grew beyond declared extent: '+name)
        require(stamp(os.fstat(leaf))==expected_stamp==stamp(leaf_stat(fd,name)),
                'stage member changed during read: '+name)
        h=legacy.hexdigest()
        if h!=row['installer_md5']:
            raise ContentMismatch('installer MD5 mismatch: '+name)
        return dict(slot=row['slot'],leaf=name,bytes=cursor,installer_md5_observed=h,sha256=custody.hexdigest())
    finally:
        os.close(leaf)


def measure_stage(path,rows):
    amount=manifest_rows(rows)
    read_flags=flags('O_NOFOLLOW','O_CLOEXEC','O_NOATIME','O_NONBLOCK','O_NOCTTY')
    wanted={r['leaf'] for r in rows}
    with directory(path) as fd:
        directory_stat=os.fstat(fd)
        require(directory_stat.st_uid==os.geteuid() and stat.S_IMODE(directory_stat.st_mode) in (0o500,0o700),
                'private owned stage directory required')
        seal=stamp(directory_stat)
        require(stamp(os.stat('.'))==seal,'not the selected working directory')
        names_only(fd,seal,wanted)
        states=preflight(fd,rows)
        require(stamp(os.fstat(fd))==seal,'stage directory changed before reading')
        matches=[compare(fd,r,states[r['leaf']],read_flags) for r in rows]
        # Check earlier entries too after the final package has been read.
        for n,s in states.items():
            require(stamp(leaf_stat(fd,n))==s,'stage member changed at final presence check: '+n)
        names_only(fd,seal,wanted)
        with directory(path) as rebound:
            require(stamp(os.fstat(rebound))==stamp(os.fstat(fd))==seal,'stage pathname rebound')
        binding=dict(device=directory_stat.st_dev,inode=directory_stat.st_ino,
                     mode=f'{stat.S_IMODE(directory_stat.st_mode):04o}',owner_uid=directory_stat.st_uid)
    return dict(packages=matches,directory_at_measurement=path,directory_binding_at_measurement=binding,
                application_requested_bytes=amount+len(rows),application_returned_bytes=amount,
                ordered_payload_set_sha256=sha256(json.dumps(matches,sort_keys=True,separators=(',',':')).encode()).hexdigest())


# Only the refusal display differs from the standalone checker. Never echo
# exceptions: local names/paths and diagnostic details are not shareable.
REASONS = {
    'wrong directory': 'WRONG_DIRECTORY',
    'nonliteral directory': 'WRONG_DIRECTORY',
    'private owned stage directory required': 'DIRECTORY_OWNER_OR_MODE',
    'exact stage names required': 'FILE_LIST',
    'package type': 'FILE_TYPE',
    'package link count': 'HARD_LINK',
    'package mode or owner': 'FILE_OWNER_OR_MODE',
    'package length': 'FILE_SIZE',
    'short package read': 'SHORT_READ',
    'missing required Linux open flag': 'LINUX_FLAGS',
    'manifest row census': 'DECLARATIONS',
    'invalid or aliased manifest row': 'DECLARATIONS',
    'aggregate package budget': 'DECLARATIONS',
    'declaration fingerprint': 'DECLARATIONS',
    'declaration extent': 'DECLARATIONS',
    'stage directory changed before census': 'CHANGED',
    'stage directory changed during census': 'CHANGED',
    'stage member changed before open': 'CHANGED',
    'stage member changed before read': 'CHANGED',
    'package grew beyond declared extent': 'CHANGED',
    'stage member changed during read': 'CHANGED',
    'not the selected working directory': 'CHANGED',
    'stage directory changed before reading': 'CHANGED',
    'stage member changed at final presence check': 'CHANGED',
    'stage pathname rebound': 'CHANGED',
    'directory changed': 'CHANGED',
}


def reason(error):
    if isinstance(error, Refused) and len(error.args) == 1 and type(error.args[0]) is str:
        return REASONS.get(error.args[0].partition(':')[0], 'OTHER')
    if isinstance(error, OSError):
        return 'FILESYSTEM_IO'
    return 'OTHER'


def main(argv):
    if argv not in (['--plan'], ['--check-private-copy']):
        print('USAGE: --plan | --check-private-copy', file=sys.stderr)
        return 2
    try:
        encoded = json.dumps(ROWS, sort_keys=True, separators=(',', ':')).encode()
        require(sha256(encoded).hexdigest() == ROSTER_PIN, 'declaration fingerprint')
        amount = manifest_rows(ROWS)
        require(len(ROWS) == 11 and amount == 14393511, 'declaration extent')
        if argv == ['--plan']:
            print(json.dumps(dict(scope='declarations_only', packages=ROWS,
                                  declared_bytes=amount), sort_keys=True))
            return 0
        current = stamp(os.stat('.'))
        path = Path.cwd()
        require(path.parts[-2:] == ('GOGame', 'ScriptFinalRelease'), 'wrong directory')
        result = measure_stage(str(path), ROWS)
        require(stamp(os.stat('.')) == current and Path.cwd() == path, 'directory changed')
        print('SCRIPT_SET_MATCH_ONLY ' + result['ordered_payload_set_sha256'])
        return 0
    except ContentMismatch:
        print('SCRIPT_SET_MISMATCH')
        return 1
    except (OSError, ValueError, KeyError, TypeError, AttributeError, OverflowError) as error:
        print('CHECK_REFUSED', reason(error), file=sys.stderr)
        return 2


if __name__ == '__main__':
    raise SystemExit(main(sys.argv[1:]))
