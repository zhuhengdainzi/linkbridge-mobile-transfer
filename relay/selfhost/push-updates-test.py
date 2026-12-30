"""Actual sender and HTTP relay receiver, with local public-release fixture bytes."""
import contextlib
import fcntl
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
import unittest
import urllib.request
import urllib.error

spec=importlib.util.spec_from_file_location('push',Path(__file__).with_name('push-updates.py'))
push=importlib.util.module_from_spec(spec);spec.loader.exec_module(push)
mirror=push.mirror
TOKEN='a'*64
ENROLLMENT='offline-enrollment-not-the-update-secret-1234'

def free_port():
    with socket.socket() as s:s.bind(('127.0.0.1',0));return s.getsockname()[1]

def fixture(root,tag,large=False):
    folder=root/tag;folder.mkdir()
    assets=[]
    for i,name in enumerate(mirror.names(tag)):
        data=(tag+name).encode()*6
        if large and i==0:data=data*((push.PART//len(data))+1)+b'remainder'
        (folder/name).write_bytes(data)
        assets.append({'name':name,'browser_download_url':f'{mirror.REPO}/releases/download/{tag}/{name}',
            'digest':'sha256:'+hashlib.sha256(data).hexdigest(),'size':len(data)})
    return [{'tag_name':tag,'draft':False,'assets':assets}],folder

def seed(root,feed,folder):
    tag,assets=mirror.parse_manifest(feed,'github')
    dest=root/tag;dest.mkdir()
    for a in assets:(dest/a['name']).write_bytes((folder/a['name']).read_bytes())
    output=mirror.mirror_manifest(tag,assets)
    mirror.write_manifest_atomic(dest,'.verified.json',output)
    mirror.write_manifest_atomic(root,'update.json',output)

class PushTest(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory();self.root=Path(self.tmp.name)
        self.mirror=self.root/'mirror';self.mirror.mkdir()
        self.sources=self.root/'sources';self.sources.mkdir()
        self.proc=None;self.port=free_port()
        self.base=f'http://127.0.0.1:{self.port}'
        self.client=push.PushClient(TOKEN,self.base+'/push')
        self.start()
    def start(self,enabled=True):
        env={**os.environ,'PORT':str(self.port),'LINKBRIDGE_ENROLLMENT':ENROLLMENT,
            'LINKBRIDGE_STATE':str(self.root/'rooms.json'),'LINKBRIDGE_UPDATE_MIRROR':str(self.mirror),
            'LINKBRIDGE_UPDATE_PUSH_TOKEN':TOKEN if enabled else ''}
        self.proc=subprocess.Popen(['node','server.mjs'],cwd=Path(__file__).parent,env=env,
            stdout=subprocess.DEVNULL,stderr=subprocess.PIPE)
        for _ in range(100):
            if self.proc.poll() is not None:self.fail('server exited: '+self.proc.stderr.read().decode())
            try:
                with urllib.request.urlopen(self.base+'/healthz',timeout=1) as r:
                    if r.status==200:return
            except OSError:pass
            time.sleep(.05)
        self.fail('server not ready')
    def stop(self):
        if self.proc:
            if self.proc.poll() is None:self.proc.terminate()
            try:self.proc.wait(5)
            except subprocess.TimeoutExpired:self.proc.kill();self.proc.wait()
            self.proc.stderr.close();self.proc=None
    def tearDown(self):
        self.stop();self.tmp.cleanup()
    def api(self,path,method='GET',body=None,headers=None,expected=200,token=TOKEN):
        if isinstance(body,(dict,list)):body=json.dumps(body).encode()
        req=urllib.request.Request(self.base+'/push'+path,data=body,method=method,
            headers={**({'Authorization':'Bearer '+token} if token else {}),**(headers or {})})
        try:
            with urllib.request.urlopen(req,timeout=10) as r:
                self.assertEqual(r.status,expected);return json.loads(r.read())
        except urllib.error.HTTPError as e:
            try:self.assertEqual(e.code,expected);return json.loads(e.read())
            finally:e.close()
    def test_staging_resume_lock_gate_and_publication(self):
        old,old_files=fixture(self.sources,'v0.4.9-preview');seed(self.mirror,old,old_files)
        original=(self.mirror/'update.json').read_bytes()
        feed,files=fixture(self.sources,'v0.5.0-preview',large=True)
        self.api('/begin','POST',feed,expected=401,token=None)
        self.api('/begin','POST',feed,expected=401,token=ENROLLMENT)
        invalid=json.loads(json.dumps(feed));invalid[0]['assets'][0]['browser_download_url']='https://example.com/private'
        self.api('/begin','POST',invalid,expected=400)
        status=self.api('/begin','POST',feed);identity=status['id']
        self.api(f'/{identity}/publish','POST',b'',expected=409)
        self.api(f'/{identity}/parts/0/2','PUT',b'!',{'X-LinkBridge-Chunk-Sha256':hashlib.sha256(b'!').hexdigest()},expected=400)
        self.api(f'/{identity}/parts/0/0','PUT',b'bad',{'X-LinkBridge-Chunk-Sha256':'0'*64},expected=409)
        a=feed[0]['assets'][0]
        data=(files/a['name']).read_bytes()[:push.PART]
        self.api(f'/{identity}/parts/0/0','PUT',data,{'X-LinkBridge-Chunk-Sha256':hashlib.sha256(data).hexdigest()})
        self.api(f'/{identity}/parts/0/0','PUT',data,{'X-LinkBridge-Chunk-Sha256':hashlib.sha256(data).hexdigest()})
        self.assertEqual(self.api(f'/{identity}')['received'][0],[0])
        self.stop();self.start() # upload resumes after relay process restart
        # Deliberate chunk corruption with unchanged length; sender's resumed
        # full digest check then retransmit repairs it.
        bad=self.mirror/'.push-staging'/identity/'asset-0'/'0.part';bad.write_bytes(b'!'*len(data))
        tag,result,upload_id=push.upload(self.client,feed,tag_expected='v0.5.0-preview',assets_dir=files,stage_only=True)
        self.assertEqual(upload_id,identity);self.assertIn('private staging',result)
        self.assertEqual((self.mirror/'update.json').read_bytes(),original)
        self.assertTrue(self.api(f'/{identity}')['verified'])
        with open(self.mirror/'.sync.lock','a+') as lock:
            fcntl.flock(lock,fcntl.LOCK_EX)
            busy=self.api(f'/{identity}/publish','POST',b'',expected=409)
            self.assertEqual(busy,{'error':'mirror_busy','verified':True})
            with self.assertRaisesRegex(push.PushError,'lock is busy'):
                push.upload(self.client,feed,assets_dir=files,publish_wait=0)
            self.assertEqual((self.mirror/'update.json').read_bytes(),original)
            self.assertTrue((self.mirror/'.push-staging'/identity/'prepared').is_dir())
        # No local packages required for a completed verified stage.
        tag,result,_=push.upload(self.client,feed,assets_dir=self.root/'nonexistent',publish_wait=0)
        self.assertIn('atomically promoted',result)
        self.assertFalse((self.mirror/'v0.4.9-preview').exists())
        self.assertTrue((self.mirror/'v0.5.0-preview').exists())
        self.assertFalse((self.mirror/'.push-staging'/identity).exists())
        with urllib.request.urlopen(self.base+'/updates/update.json') as r:public=json.load(r)
        t,assets=mirror.parse_manifest(public,'mirror');self.assertEqual(t,tag)
        for item in assets:
            with urllib.request.urlopen(self.base+'/updates/'+tag+'/'+item['name']) as r:
                self.assertEqual(hashlib.sha256(r.read()).hexdigest(),item['digest'][7:])
        self.assertIn('already published',push.upload(self.client,feed,assets_dir=self.root/'nonexistent')[1])
        self.api('/begin','POST',old,expected=409)
        changed=json.loads(json.dumps(feed));changed[0]['assets'][0]['digest']='sha256:'+'1'*64
        self.api('/begin','POST',changed,expected=409)
    def test_disabled_route_and_failed_verify_keeps_old_feed(self):
        old,files=fixture(self.sources,'v0.4.9-preview');seed(self.mirror,old,files)
        original=(self.mirror/'update.json').read_bytes()
        feed,files=fixture(self.sources,'v0.5.0-preview')
        self.stop();self.start(False);self.api('/begin','POST',feed,expected=404)
        self.stop();self.start()
        result=self.api('/begin','POST',feed);identity=result['id']
        for j,a in enumerate(feed[0]['assets']):
            wrong=b'1'*a['size']
            self.api(f'/{identity}/parts/{j}/0','PUT',wrong,{'X-LinkBridge-Chunk-Sha256':hashlib.sha256(wrong).hexdigest()})
        self.api(f'/{identity}/verify','POST',b'',expected=409)
        self.assertEqual((self.mirror/'update.json').read_bytes(),original)
        self.assertFalse((self.mirror/'v0.5.0-preview').exists())
        self.assertTrue((self.mirror/'v0.4.9-preview').exists())
        push.upload(self.client,feed,assets_dir=files,publish_wait=0)
        self.assertTrue((self.mirror/'v0.5.0-preview').exists())

if __name__=='__main__':unittest.main()
