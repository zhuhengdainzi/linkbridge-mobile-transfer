#!/usr/bin/env python3
"""Download and verify the complete public release, push it via authenticated HTTPS.

The push secret is separate from relay/phone enrollment and is read from
LINKBRIDGE_UPDATE_PUSH_TOKEN. Never passed in URLs, arguments, logs or redirects.
"""
import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import time
import urllib.error
import urllib.request

spec=importlib.util.spec_from_file_location('linkbridge_mirror',Path(__file__).with_name('sync-updates.py'))
mirror=importlib.util.module_from_spec(spec);spec.loader.exec_module(mirror)

BASE='https://hengnuoan.cn/linkbridge/push'
PART=4*1024**2
ID=re.compile(r'[a-f0-9]{64}\Z')
class PushError(Exception):
    def __init__(self,message,code=None):super().__init__(message);self.code=code

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self,*args,**kwargs):
        raise PushError('Push redirect refused')

class PushClient:
    def __init__(self,token,base=BASE):
        if not isinstance(token,str) or not ID.fullmatch(token):raise PushError('Missing or invalid push secret')
        self.token=token;self.base=base.rstrip('/')
        self.opener=urllib.request.build_opener(NoRedirect())
    def request(self,route,method='GET',data=None,headers=None,retries=3):
        if not route.startswith('/') or '?' in route or '#' in route:raise PushError('Invalid push route')
        all_headers={'Authorization':'Bearer '+self.token,'Accept':'application/json',**(headers or {})}
        req=urllib.request.Request(self.base+route,data=data,method=method,headers=all_headers)
        for attempt in range(retries):
            try:
                with self.opener.open(req,timeout=120) as r:
                    body=r.read(256*1024+1)
                    if len(body)>256*1024:raise PushError('Oversized push response')
                    if r.status!=200:raise PushError('Unexpected push status')
                    value=json.loads(body)
                    if not isinstance(value,dict):raise PushError('Invalid push response')
                    return value
            except urllib.error.HTTPError as e:
                try:
                    body=e.read(4096)
                    error=json.loads(body).get('error','receiver_error')
                    if not isinstance(error,str) or not re.fullmatch(r'[a-z_]{1,40}',error):error='receiver_error'
                except Exception:error='receiver_error'
                finally:e.close()
                if error=='mirror_busy':return {'error':'mirror_busy','verified':True}
                if (e.code not in (429,500,502,503,504) and error!='upload_busy') or attempt==retries-1:
                    raise PushError(f'Receiver returned HTTP {e.code}: {error}',error) from None
            except (OSError,ValueError):
                if attempt==retries-1:raise PushError('Push connection failed') from None
            time.sleep(2**attempt)
        raise PushError('Push retries exhausted')

def normalized(payload):
    tag,assets=mirror.parse_manifest(payload,'github')
    return tag,assets,[{'tag_name':tag,'draft':False,'assets':assets}]

def status_id(status,tag):
    identity=status.get('id')
    if not isinstance(identity,str) or not ID.fullmatch(identity) or status.get('tag')!=tag:
        raise PushError('Unexpected upload identity')
    return identity

def status_received(status,assets):
    lists=status.get('received')
    if not isinstance(lists,list) or len(lists)!=3:raise PushError('Invalid chunk status')
    out=[]
    for a,indices in zip(assets,lists):
        count=(a['size']+PART-1)//PART
        if not isinstance(indices,list) or len(indices)>count or any(type(i) is not int or i<0 or i>=count for i in indices):
            raise PushError('Invalid received chunk indices')
        out.append(set(indices))
    return out

def upload(client,payload,tag_expected=None,assets_dir=None,stage_only=False,publish_wait=600):
    tag,assets,feed=normalized(payload)
    if tag_expected and tag!=tag_expected:raise PushError('Requested tag is not the current verified public release')
    status=client.request('/begin','POST',json.dumps(feed,separators=(',',':')).encode(),{'Content-Type':'application/json'})
    identity=status_id(status,tag)
    expected_identity=hashlib.sha256(json.dumps(feed,separators=(',',':')).encode()).hexdigest()
    if identity!=expected_identity:raise PushError('Server returned unexpected manifest digest')
    if status.get('committed') is True and status.get('verified') is True:
        return tag,'already published and independently verified',identity
    # Reconfirm any on-disk prepared marker before trusting a resumed stage.
    # If interrupted/corrupt staging is detected, the verified public feed
    # still supplies exact hashes; repair only the affected release's staging.
    if status.get('verified') is True:
        try:
            status=client.request(f'/{identity}/verify','POST',b'')
        except PushError as e:
            if e.code not in ('verification_failed','publish_failed'):raise
            status=client.request(f'/{identity}')
            if status.get('verified') is True:raise
    if status.get('verified') is not True:
        received=status_received(status,assets)
        # Only new/incomplete staging requires local files. Validate each full
        # package before transmitting any of its chunks.
        with tempfile.TemporaryDirectory(prefix='lb-push-download-') as directory:
            folder=Path(assets_dir) if assets_dir else Path(directory)
            for a in assets:
                file=folder/a['name']
                if assets_dir is None:mirror.download(mirror.remote_open,a,file)
                if not mirror.verify_file(file,a):raise PushError('Local source package checksum or size mismatch')
            def transfer(skip):
                for j,a in enumerate(assets):
                    file=folder/a['name'];count=(a['size']+PART-1)//PART
                    with mirror.nofollow_read(file) as f:
                        for i in range(count):
                            expected=min(PART,a['size']-i*PART);data=f.read(expected)
                            if len(data)!=expected:raise PushError('Local file changed during upload')
                            if i in skip[j]:continue
                            reply=client.request(f'/{identity}/parts/{j}/{i}','PUT',data,{
                                'Content-Type':'application/octet-stream','X-LinkBridge-Chunk-Sha256':hashlib.sha256(data).hexdigest()})
                            if reply.get('ok') is not True or reply.get('index')!=i:raise PushError('Chunk acknowledgment invalid')
                    print(f'{a["name"]}: all {count} chunks staged',flush=True)
            transfer(received)
            try:
                status=client.request(f'/{identity}/verify','POST',b'')
            except PushError as e:
                if e.code!='verification_failed':raise
                # A full part with the right size may have been corrupted on
                # disk. Re-send all validated bytes once; the server replaces
                # only mismatching chunks and verifies the complete release.
                transfer([set(),set(),set()])
                status=client.request(f'/{identity}/verify','POST',b'')
        if status_id(status,tag)!=identity or status.get('verified') is not True:raise PushError('Server staging verification failed')
    if status_id(status,tag)!=identity or status.get('verified') is not True:raise PushError('Server staging verification failed')
    if stage_only:return tag,'all three packages verified in private staging; public manifest unchanged',identity
    # Non-blocking server flock means an existing pull continues undisturbed.
    # A busy lock leaves the stage intact for a later workflow_dispatch.
    deadline=time.monotonic()+publish_wait
    while True:
        try:
            reply=client.request(f'/{identity}/publish','POST',b'')
        except PushError:
            # An interrupted HTTP response can follow a successful commit.
            # Recheck begin rather than blindly republishing absent staging.
            checked=client.request('/begin','POST',json.dumps(feed,separators=(',',':')).encode(),{'Content-Type':'application/json'})
            if checked.get('committed') is True and checked.get('verified') is True and status_id(checked,tag)==identity:
                return tag,'publication verified after interrupted acknowledgment',identity
            raise
        if reply.get('error')=='mirror_busy' and reply.get('verified') is True:
            if time.monotonic()>=deadline:
                raise PushError('All three packages verified, but mirror lock is busy. Stage retained; rerun to publish.') 
            time.sleep(min(20,max(0,deadline-time.monotonic())));continue
        if status_id(reply,tag)!=identity or reply.get('committed') is not True or reply.get('verified') is not True:
            raise PushError('Publication acknowledgment invalid')
        return tag,'all three packages verified and public manifest atomically promoted',identity

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--manifest',required=True,help='update.json from trusted main checkout')
    parser.add_argument('--tag',default='')
    parser.add_argument('--stage-only',action='store_true')
    parser.add_argument('--assets-directory',help='optional predownloaded verified GitHub release files')
    parser.add_argument('--publish-wait',type=int,default=600)
    args=parser.parse_args()
    if not 0<=args.publish_wait<=1200:parser.error('publish-wait must be 0..1200 seconds')
    try:
        client=PushClient(os.environ.get('LINKBRIDGE_UPDATE_PUSH_TOKEN'))
        tag,result,identity=upload(client,mirror.read_local(Path(args.manifest)),args.tag,args.assets_directory,args.stage_only,args.publish_wait)
        print(f'{tag}: {result}\nUpload ID: {identity}')
        return 0
    except PushError as e:
        print(f'Push stopped: {e}',file=sys.stderr);return 1
    except (mirror.MirrorError,OSError,ValueError):
        # Never print URL query strings, request headers, tokens or local paths.
        print('Push stopped: source validation, filesystem or response error',file=sys.stderr);return 1

if __name__=='__main__':raise SystemExit(main())
