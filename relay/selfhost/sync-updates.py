#!/usr/bin/env python3
"""Fetch public LinkBridge releases, validate all three assets, and promote atomically.
No GitHub token or private relay data is read. Run only with a dedicated mirror folder.
"""
import argparse
import contextlib
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import sys
import tempfile
import urllib.parse
import urllib.request

REPO = 'https://github.com/zhuhengdainzi/linkbridge-mobile-transfer'
FEED = 'https://api.github.com/repos/zhuhengdainzi/linkbridge-mobile-transfer/contents/update.json?ref=main'
MIRROR = 'https://hengnuoan.cn/linkbridge/updates'
TAG_RE = re.compile(r'v([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})-preview\Z')
DIGEST_RE = re.compile(r'sha256:[0-9a-fA-F]{64}\Z')
MAX_MANIFEST = 128 * 1024
MAX_ASSET = 512 * 1024**2
MAX_TOTAL = 3 * MAX_ASSET
REDIRECT_HOSTS = {'api.github.com','github.com','raw.githubusercontent.com','release-assets.githubusercontent.com',
                  'objects.githubusercontent.com','github-releases.githubusercontent.com',
                  'objects-origin.githubusercontent.com'}
CHUNK = 256 * 1024
class MirrorError(Exception): pass

def fail(message):
    raise MirrorError(message)

def version(tag):
    match = TAG_RE.fullmatch(tag) if isinstance(tag,str) else None
    if not match:
        fail('Invalid release tag')
    return tuple(map(int,match.group(1).split('.')))

def names(tag):
    v = TAG_RE.fullmatch(tag).group(1)
    return [f'LinkBridge-Windows-x64-v{v}.exe',f'LinkBridge-Android-arm64-v{v}.apk',
            f'LinkBridge-iOS-v{v}-unsigned.ipa']

def parse_manifest(payload,source):
    if not isinstance(payload,list) or len(payload)!=1 or not isinstance(payload[0],dict):
        fail('Invalid complete release manifest')
    release=payload[0]
    tag=release.get('tag_name')
    version(tag)
    if release.get('draft') is not False or not isinstance(release.get('assets'),list):
        fail('Incomplete release')
    wanted=names(tag)
    byname={}
    prefix=f'{REPO}/releases/download/{tag}/' if source=='github' else f'{MIRROR}/{tag}/'
    for item in release['assets']:
        if not isinstance(item,dict): continue
        n=item.get('name')
        if not isinstance(n,str) or n not in wanted: continue
        if n in byname: fail('Duplicate asset')
        size=item.get('size')
        digest=item.get('digest')
        if type(size) is not int or not 0<size<=MAX_ASSET or not isinstance(digest,str) or not DIGEST_RE.fullmatch(digest) or item.get('browser_download_url')!=prefix+n:
            fail('Invalid expected asset')
        byname[n]={'name':n,'browser_download_url':prefix+n,'digest':digest.lower(),'size':size}
    if set(byname)!=set(wanted) or sum(x['size'] for x in byname.values())>MAX_TOTAL:
        fail('Missing expected platform package or release exceeds size bound')
    return tag,[byname[n] for n in wanted]

def load_json_bytes(data):
    if len(data)>MAX_MANIFEST:
        fail('Manifest exceeds size bound')
    try:
        return json.loads(data)
    except (UnicodeDecodeError,json.JSONDecodeError):
        fail('Invalid JSON manifest')

def mirror_manifest(tag,assets):
    return [{'tag_name':tag,'draft':False,'assets':[
        {**a,'browser_download_url':f'{MIRROR}/{tag}/{a["name"]}'} for a in assets]}]

def payload_bytes(payload):
    return (json.dumps(payload,ensure_ascii=False,indent=2)+'\n').encode('utf-8')

def nofollow_read(file):
    """Require a regular file, reject symlinks including final component."""
    fd=os.open(file,os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK)
    try:
        if not stat.S_ISREG(os.fstat(fd).st_mode): fail('Non-regular mirror file')
        return os.fdopen(fd,'rb')
    except BaseException:
        os.close(fd)
        raise

def file_exists(file):
    return os.path.lexists(file)

def real_dir(directory):
    try:
        return stat.S_ISDIR(directory.lstat().st_mode)
    except FileNotFoundError:
        return False

def read_local(file):
    with nofollow_read(file) as f:
        return load_json_bytes(f.read(MAX_MANIFEST+1))

def safe_remote(url):
    u=urllib.parse.urlsplit(url)
    if u.scheme!='https' or u.hostname not in REDIRECT_HOSTS or u.username is not None or u.password is not None or u.port not in (None,443):
        fail('Unexpected download redirect')

class SafeRedirect(urllib.request.HTTPRedirectHandler):
    max_redirections=8
    def redirect_request(self,req,fp,code,msg,headers,newurl):
        safe_remote(newurl)
        return super().redirect_request(req,fp,code,msg,headers,newurl)

def remote_open(url):
    safe_remote(url)
    opener=urllib.request.build_opener(SafeRedirect())
    req=urllib.request.Request(url,headers={'User-Agent':'LinkBridge-public-update-mirror','Accept':'application/vnd.github.raw+json' if url==FEED else '*/*','Accept-Encoding':'identity'})
    response=opener.open(req,timeout=45)
    try:
        safe_remote(response.geturl())
        if response.status!=200:
            fail('Unexpected source HTTP response')
        return response
    except BaseException:
        response.close();raise

def fetch_feed(open_url):
    with open_url(FEED) as f:
        return load_json_bytes(f.read(MAX_MANIFEST+1))

def fsync_directory(folder):
    fd=os.open(folder,os.O_DIRECTORY|os.O_RDONLY|os.O_NOFOLLOW)
    try: os.fsync(fd)
    finally: os.close(fd)

def same_assets(a,b):
    return [(x['name'],x['size'],x['digest']) for x in a]==[(x['name'],x['size'],x['digest']) for x in b]

def verify_file(file,asset):
    try:
        with nofollow_read(file) as f:
            if os.fstat(f.fileno()).st_size!=asset['size']: return False
            digest=hashlib.sha256()
            size=0
            while data:=f.read(CHUNK):
                size+=len(data)
                if size>asset['size']:return False
                digest.update(data)
            return size==asset['size'] and digest.hexdigest()==asset['digest'][7:]
    except (OSError,MirrorError):
        return False

def marker_matches(directory,tag,assets):
    try:
        local_tag,local_assets=parse_manifest(read_local(directory/'.verified.json'),'mirror')
        return local_tag==tag and same_assets(local_assets,assets)
    except (OSError,MirrorError):
        return False

def verified_dir(directory,tag,assets):
    return real_dir(directory) and marker_matches(directory,tag,assets) and all(verify_file(directory/a['name'],a) for a in assets)

def write_manifest_atomic(root,name,payload):
    fd,temp=tempfile.mkstemp(prefix='.manifest-',dir=root)
    try:
        with os.fdopen(fd,'wb') as f:
            f.write(payload_bytes(payload))
            f.flush();os.fsync(f.fileno())
        os.replace(temp,root/name)
        fsync_directory(root)
    finally:
        if os.path.exists(temp):os.unlink(temp)

def download(open_url,asset,destination):
    digest=hashlib.sha256();size=0
    with open_url(asset['browser_download_url']) as remote, destination.open('xb') as f:
        length=remote.headers.get('Content-Length')
        if length is not None and length != str(asset['size']):
            fail('Source asset length mismatch')
        while data:=remote.read(CHUNK):
            size+=len(data)
            if size>asset['size']:fail('Source asset exceeds declared size')
            digest.update(data);f.write(data)
        if size!=asset['size'] or digest.hexdigest()!=asset['digest'][7:]:
            fail('Source package digest or size mismatch')
        f.flush();os.fsync(f.fileno())

def prune_verified(root,current_tag,keep=2):
    """Prune older *mirror-only* dirs, never unknown directories or active version."""
    candidates=[]
    for child in root.iterdir():
        if not TAG_RE.fullmatch(child.name) or not real_dir(child):continue
        try:
            t,a=parse_manifest(read_local(child/'.verified.json'),'mirror')
            if t!=child.name or version(t)>version(current_tag):continue
            expected={x['name'] for x in a}|{'.verified.json'}
            if {p.name for p in child.iterdir()}!=expected:continue
            # Only directories bearing our validated marker and actual matching
            # packages count toward retention; no unknown files/symlinks removed.
            if not verified_dir(child,t,a):continue
            candidates.append((version(t),child))
        except (OSError,MirrorError):
            continue
    candidates.sort(reverse=True)
    for _,child in candidates[max(keep,2):]:
        if child.name!=current_tag:
            try:
                shutil.rmtree(child)
                fsync_directory(root)
            except OSError:
                print('Warning: old mirror version could not be pruned',file=sys.stderr)

def sync(root,open_url=remote_open):
    root=Path(root).absolute()
    # Reject mirror-directory symlinks. Dedicated folder must be selected
    # explicitly. No deletion occurs outside validated version subfolders.
    if file_exists(root) and not real_dir(root):fail('Not a real mirror directory')
    root.mkdir(parents=True,exist_ok=True,mode=0o700)
    lock_path=root/'.sync.lock'
    with os.fdopen(os.open(lock_path,os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600),'r+') as lock:
        if not stat.S_ISREG(os.fstat(lock.fileno()).st_mode):fail('Invalid mirror lock')
        fcntl.flock(lock,fcntl.LOCK_EX)
        tag,assets=parse_manifest(fetch_feed(open_url),'github')
        active=root/'update.json'
        old_tag=None
        if file_exists(active):
            old_tag,old_assets=parse_manifest(read_local(active),'mirror')
            if version(tag)<version(old_tag):fail('Refusing to downgrade mirror')
            if version(tag)==version(old_tag) and (tag!=old_tag or not same_assets(assets,old_assets)):
                fail('Refusing to replace already published version with different bytes')
        dest=root/tag
        output=mirror_manifest(tag,assets)
        if file_exists(dest) and not real_dir(dest):
            fail('Version path is not a real directory')
        if verified_dir(dest,tag,assets):
            if old_tag!=tag:write_manifest_atomic(root,'update.json',output)
            prune_verified(root,tag)
            return tag,'verified unchanged' if old_tag==tag else 'promoted verified existing files'
        # A staged version contains all three validated package files. Do not
        # expose it via HTTP while staging; old update.json is untouched.
        if shutil.disk_usage(root).free < sum(a['size'] for a in assets)+16*1024**2:
            fail('Insufficient mirror disk space')
        stage=Path(tempfile.mkdtemp(prefix='.stage-',dir=root))
        try:
            for asset in assets:download(open_url,asset,stage/asset['name'])
            write_manifest_atomic(stage,'.verified.json',output)
            if not verified_dir(stage,tag,assets):fail('Staged verification failed')
            if file_exists(dest):
                # If recovering a corrupted existing mirror of the same
                # immutable release, replace only expected files after all
                # downloads were verified. Never overwrite an unrecognized dir.
                if not real_dir(dest) or not marker_matches(dest,tag,assets):
                    fail('Refusing to replace unknown or conflicting version directory')
                expected={a['name'] for a in assets}|{'.verified.json'}
                if not {p.name for p in dest.iterdir()}<=expected:
                    fail('Unexpected contents in version directory')
                for asset in assets:os.replace(stage/asset['name'], dest/asset['name'])
                os.replace(stage/'.verified.json',dest/'.verified.json')
                fsync_directory(dest)
            else:
                os.rename(stage,dest)
                fsync_directory(root)
            if not verified_dir(dest,tag,assets):fail('Promoted verification failed')
            write_manifest_atomic(root,'update.json',output)
            prune_verified(root,tag)
            return tag,'promoted all three verified packages'
        finally:
            if real_dir(stage):shutil.rmtree(stage)

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--directory',default=os.environ.get('LINKBRIDGE_UPDATE_MIRROR'))
    args=parser.parse_args()
    if not args.directory:parser.error('Provide --directory or LINKBRIDGE_UPDATE_MIRROR')
    try:
        tag,result=sync(args.directory)
        print(f'{tag}: {result}')
    except MirrorError as e:
        print(f'Mirror not changed: {e}',file=sys.stderr);return 1
    except (OSError,ValueError):
        # Do not log signed GitHub CDN URLs, request headers, or private paths.
        print('Mirror not changed: filesystem, network or response error',file=sys.stderr);return 1
    return 0

if __name__=='__main__':
    raise SystemExit(main())
