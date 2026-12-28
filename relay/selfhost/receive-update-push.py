#!/usr/bin/env python3
"""Local-only helper for the authenticated LinkBridge HTTPS push receiver.

No network, no credentials, no shell execution. The HTTP handler supplies a
digest-named staging directory below the explicitly configured mirror root.
"""
import argparse
import fcntl
import hashlib
import importlib.util
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import sys
import tempfile

spec=importlib.util.spec_from_file_location('linkbridge_mirror',Path(__file__).with_name('sync-updates.py'))
mirror=importlib.util.module_from_spec(spec)
spec.loader.exec_module(mirror)

PART=4*1024**2
ID=re.compile(r'[a-f0-9]{64}\Z')
class Busy(Exception):pass
class Conflict(Exception):pass
class StageBusy(Exception):pass

def stage(root,identity):
    if not mirror.real_dir(root) or not ID.fullmatch(identity):
        mirror.fail('Invalid mirror or upload identity')
    base=root/'.push-staging'
    folder=base/identity
    if not mirror.real_dir(base) or not mirror.real_dir(folder):
        mirror.fail('Invalid stage directory')
    with mirror.nofollow_read(folder/'manifest.json') as f:
        raw=f.read(mirror.MAX_MANIFEST+1)
    if hashlib.sha256(raw).hexdigest()!=identity:
        mirror.fail('Manifest identity mismatch')
    tag,assets=mirror.parse_manifest(mirror.load_json_bytes(raw),'github')
    return folder,tag,assets

def current(root,tag,assets):
    file=root/'update.json'
    if not mirror.file_exists(file):return False
    old,old_assets=mirror.parse_manifest(mirror.read_local(file),'mirror')
    if mirror.version(tag)<mirror.version(old):raise Conflict('Downgrade refused')
    if mirror.version(tag)==mirror.version(old):
        if tag!=old or not mirror.same_assets(assets,old_assets):raise Conflict('Version conflict')
        return True
    return False

def expected_files(assets):
    return {a['name'] for a in assets}|{'.verified.json'}

def controlled_directory(folder,assets):
    return mirror.real_dir(folder) and all(
        p.name in expected_files(assets) and stat.S_ISREG(p.lstat().st_mode)
        for p in folder.iterdir())

def verify(folder,tag,assets):
    prepared=folder/'prepared'
    if mirror.verified_dir(prepared,tag,assets):return
    if mirror.file_exists(prepared):
        if not controlled_directory(prepared,assets):
            mirror.fail('Unknown prepared directory')
        # A corrupt prepared copy is not an immutable verified stage. Remove
        # only its exact known package/marker files so chunks can be repaired.
        shutil.rmtree(prepared)
        mirror.fsync_directory(folder)
    required=sum(a['size'] for a in assets)
    if shutil.disk_usage(folder).free < required+16*1024**2:
        mirror.fail('Insufficient staged disk space')
    temp=Path(tempfile.mkdtemp(prefix='.assemble-',dir=folder))
    try:
        for j,asset in enumerate(assets):
            digest=hashlib.sha256();total=0
            parts=folder/f'asset-{j}'
            if not mirror.real_dir(parts):mirror.fail('Missing chunk directory')
            with (temp/asset['name']).open('xb') as out:
                for i in range((asset['size']+PART-1)//PART):
                    expected=min(PART,asset['size']-i*PART)
                    with mirror.nofollow_read(parts/f'{i}.part') as f:
                        if os.fstat(f.fileno()).st_size!=expected:mirror.fail('Incorrect chunk length')
                        n=0
                        while data:=f.read(mirror.CHUNK):
                            n+=len(data);total+=len(data)
                            if n>expected or total>asset['size']:mirror.fail('Excess chunk bytes')
                            digest.update(data);out.write(data)
                        if n!=expected:mirror.fail('Incomplete chunk')
                if total!=asset['size'] or digest.hexdigest()!=asset['digest'][7:]:
                    mirror.fail('Package checksum mismatch')
                out.flush();os.fsync(out.fileno())
        mirror.write_manifest_atomic(temp,'.verified.json',mirror.mirror_manifest(tag,assets))
        if not mirror.verified_dir(temp,tag,assets):mirror.fail('Assembled verification failed')
        if mirror.file_exists(prepared):
            # Only our complete set of known regular files can be replaced.
            if not controlled_directory(prepared,assets):mirror.fail('Unknown prepared directory')
            shutil.rmtree(prepared)
        os.rename(temp,prepared);mirror.fsync_directory(folder)
    finally:
        if mirror.real_dir(temp):shutil.rmtree(temp)

def publish(root,folder,tag,assets):
    prepared=folder/'prepared'
    if not mirror.verified_dir(prepared,tag,assets):
        mirror.fail('Verified staging required')
    # All slow network, chunk assembly and staging hashes finished before the
    # existing pull synchronizer's lock is attempted. Never kill a pull job.
    lock_path=root/'.sync.lock'
    with os.fdopen(os.open(lock_path,os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600),'r+') as lock:
        if not stat.S_ISREG(os.fstat(lock.fileno()).st_mode):mirror.fail('Invalid mirror lock')
        try:fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
        except BlockingIOError:raise Busy()
        same=current(root,tag,assets)
        dest=root/tag;output=mirror.mirror_manifest(tag,assets)
        if mirror.verified_dir(dest,tag,assets):
            if not same:mirror.write_manifest_atomic(root,'update.json',output)
            mirror.prune_verified(root,tag)
            return
        if mirror.file_exists(dest):
            if not controlled_directory(dest,assets) or not mirror.marker_matches(dest,tag,assets):
                raise Conflict('Unknown or conflicting version directory')
            # Same immutable release: all source bytes were verified first.
            # In place repair replaces each file atomically; existing feed is
            # untouched until all repaired files are in place.
            for a in assets:os.replace(prepared/a['name'],dest/a['name'])
            os.replace(prepared/'.verified.json',dest/'.verified.json')
            mirror.fsync_directory(dest)
        else:
            os.rename(prepared,dest);mirror.fsync_directory(root)
        # The prepared directory was independently hashed before locking,
        # immutable for this request; only this service controls staging.
        # The existing active feed remains intact until the final atomic rename.
        mirror.write_manifest_atomic(root,'update.json',output)
        mirror.prune_verified(root,tag)

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--directory',required=True)
    parser.add_argument('--id',required=True)
    parser.add_argument('--operation',required=True,choices=('inspect','verify','publish'))
    args=parser.parse_args()
    def interrupt(signum,frame):raise mirror.MirrorError('Receiver interrupted')
    # Let interrupted assembly remove its temporary directory in finally.
    signal.signal(signal.SIGTERM,interrupt)
    signal.signal(signal.SIGHUP,interrupt)
    try:
        root=Path(args.directory).absolute()
        folder,tag,assets=stage(root,args.id)
        # Serializes re-entrant or orphaned helper processes after a relay
        # restart. The outer HTTP service also serializes each stage normally.
        lock_path=folder/'.operation.lock'
        with os.fdopen(os.open(lock_path,os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600),'r+') as stage_lock:
            if not stat.S_ISREG(os.fstat(stage_lock.fileno()).st_mode):mirror.fail('Invalid stage lock')
            try:fcntl.flock(stage_lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
            except BlockingIOError:raise StageBusy()
            if args.operation=='inspect':
                before=current(root,tag,assets)
                # Never announce a no-op based on a damaged or incomplete mirror.
                ok=before and mirror.verified_dir(root/tag,tag,assets) and current(root,tag,assets)
                print('published' if ok else 'needs_upload')
            elif args.operation=='verify':
                verify(folder,tag,assets);print('verified')
            else:
                publish(root,folder,tag,assets);print('published')
        return 0
    except Busy:
        return 75
    except StageBusy:
        return 76
    except Conflict:
        return 73
    except mirror.MirrorError:
        return 65
    except FileNotFoundError:
        return 65 if args.operation=='verify' else 74
    except (OSError,ValueError):
        # Do not expose private paths or the public source's signed CDN URLs.
        return 74

if __name__=='__main__':raise SystemExit(main())
