import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import tempfile
import unittest

spec=importlib.util.spec_from_file_location('mirror',Path(__file__).with_name('sync-updates.py'))
mirror=importlib.util.module_from_spec(spec);spec.loader.exec_module(mirror)

class Response(io.BytesIO):
    def __init__(self,data):
        super().__init__(data);self.headers={'Content-Length':str(len(data))}

class Fixture:
    def __init__(self,tag,corrupt=False):
        self.tag=tag;self.urls={};self.calls=[]
        assets=[]
        for i,name in enumerate(mirror.names(tag)):
            url=f'{mirror.REPO}/releases/download/{tag}/{name}'
            data=(tag+name).encode()*5
            assets.append({'name':name,'digest':'sha256:'+hashlib.sha256(data).hexdigest(),
                           'size':len(data),'browser_download_url':url})
            self.urls[url]=bytes([123])*len(data) if corrupt and i==2 else data
        self.urls[mirror.FEED]=json.dumps([{'tag_name':tag,'draft':False,'assets':assets}]).encode()
    def __call__(self,url):
        self.calls.append(url)
        return Response(self.urls[url])

class MirrorTest(unittest.TestCase):
    def test_verified_promotion_retention_failure_and_repair(self):
        with tempfile.TemporaryDirectory() as d:
            root=Path(d)/'mirror';root.mkdir()
            unknown=root/'v0.0.1-preview';unknown.mkdir();(unknown/'keep.txt').write_text('not a mirror version')
            first=Fixture('v0.4.5-preview')
            self.assertEqual(mirror.sync(root,first),(first.tag,'promoted all three verified packages'))
            manifest=root/'update.json';original=manifest.read_bytes()
            tag,assets=mirror.parse_manifest(json.loads(original),'mirror')
            self.assertEqual(tag,first.tag)
            self.assertTrue(mirror.verified_dir(root/tag,tag,assets))
            self.assertEqual(len(first.calls),4)
            repeat=Fixture(first.tag)
            self.assertEqual(mirror.sync(root,repeat)[1],'verified unchanged')
            self.assertEqual(repeat.calls,[mirror.FEED])
            self.assertEqual(manifest.read_bytes(),original)
            bad=Fixture('v0.4.6-preview',corrupt=True)
            with self.assertRaises(mirror.MirrorError):mirror.sync(root,bad)
            self.assertEqual(manifest.read_bytes(),original)
            self.assertFalse((root/bad.tag).exists())
            self.assertFalse(list(root.glob('.stage-*')))
            newer=Fixture('v0.4.6-preview');mirror.sync(root,newer)
            newer_bytes=manifest.read_bytes()
            self.assertFalse((root/first.tag).exists())
            self.assertTrue((root/newer.tag).exists())
            with self.assertRaises(mirror.MirrorError):mirror.sync(root,Fixture(first.tag))
            self.assertEqual(manifest.read_bytes(),newer_bytes)
            latest=Fixture('v0.4.7-preview');mirror.sync(root,latest)
            self.assertFalse((root/first.tag).exists())
            self.assertFalse((root/newer.tag).exists())
            self.assertTrue((root/latest.tag).exists())
            self.assertTrue(unknown.exists())
            self.assertTrue((unknown/'keep.txt').exists())
            last=manifest.read_bytes()
            # Re-publishing same version with altered hash must be rejected.
            changed=Fixture(latest.tag)
            feed=json.loads(changed.urls[mirror.FEED]);feed[0]['assets'][0]['digest']='sha256:'+'0'*64
            changed.urls[mirror.FEED]=json.dumps(feed).encode()
            with self.assertRaises(mirror.MirrorError):mirror.sync(root,changed)
            self.assertEqual(manifest.read_bytes(),last)
            # Corrupt local file (same length) and repair using verified staging.
            package=root/latest.tag/mirror.names(latest.tag)[1]
            package.write_bytes(b'!'*package.stat().st_size)
            mirror.sync(root,Fixture(latest.tag))
            self.assertEqual(manifest.read_bytes(),last)
            t,a=mirror.parse_manifest(json.loads(last),'mirror')
            self.assertTrue(mirror.verified_dir(root/t,t,a))
    def test_manifest_validation_and_symlinks(self):
        with tempfile.TemporaryDirectory() as d:
            root=Path(d)/'m';root.mkdir()
            fixture=Fixture('v0.4.5-preview')
            payload=json.loads(fixture.urls[mirror.FEED])
            payload[0]['assets'][1]['browser_download_url']='https://evil.example/'
            fixture.urls[mirror.FEED]=json.dumps(payload).encode()
            with self.assertRaises(mirror.MirrorError):mirror.sync(root,fixture)
            self.assertFalse((root/'update.json').exists())
            outside=Path(d)/'outside';outside.mkdir();(outside/'private').write_text('no')
            (root/'v0.4.5-preview').symlink_to(outside,target_is_directory=True)
            with self.assertRaises(mirror.MirrorError):mirror.sync(root,Fixture('v0.4.5-preview'))
            self.assertEqual((outside/'private').read_text(),'no')

if __name__=='__main__':unittest.main()
