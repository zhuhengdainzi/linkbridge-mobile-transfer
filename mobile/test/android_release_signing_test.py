"""Test release guardrails without opening any real keystore or creating a key."""
import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

spec=importlib.util.spec_from_file_location("signer",Path(__file__).parent.parent/"configure_release_signing.py")
signer=importlib.util.module_from_spec(spec)
spec.loader.exec_module(signer)

class ReleaseSigningTests(unittest.TestCase):
    def test_exact_template_replaces_default_debug_signer(self):
        with tempfile.TemporaryDirectory() as folder:
            gradle=Path(folder)/"build.gradle.kts"
            gradle.write_text(signer.OLD, encoding="utf-8")
            signer.configure_gradle(gradle)
            updated=gradle.read_text(encoding="utf-8")
            self.assertIn('signingConfigs.getByName("linkbridgeRelease")',updated)
            self.assertNotIn('signingConfigs.getByName("debug")',updated)
            self.assertNotIn('private-key-value',updated)
            with self.assertRaises(ValueError): signer.configure_gradle(gradle)
    def test_missing_secret_does_not_write_or_fallback(self):
        with tempfile.TemporaryDirectory() as folder, patch.dict(os.environ,{signer.CERT:"a"*64,signer.B64:"",signer.PASSWORD:""},clear=False):
            key=Path(folder)/"fake.p12"
            gradle=Path(folder)/"build.gradle.kts"
            gradle.write_text(signer.OLD,encoding="utf-8")
            with self.assertRaises(ValueError): signer.prepare(key,gradle)
            self.assertFalse(key.exists())
            self.assertEqual(gradle.read_text(encoding="utf-8"),signer.OLD)
    def test_wrong_certificate_removes_temporary_key_before_build(self):
        with tempfile.TemporaryDirectory() as folder, patch.dict(os.environ,{signer.CERT:"a"*64,signer.B64:"dGVzdA==",signer.PASSWORD:"test-only-placeholder"},clear=False):
            key=Path(folder)/"fake.p12"
            gradle=Path(folder)/"build.gradle.kts"
            gradle.write_text(signer.OLD,encoding="utf-8")
            with patch.object(signer.subprocess,"run",return_value=subprocess.CompletedProcess([],0,b"fake-cert",b"")):
                with self.assertRaises(ValueError): signer.prepare(key,gradle)
            self.assertFalse(key.exists())
            self.assertEqual(gradle.read_text(encoding="utf-8"),signer.OLD)
    def test_verify_rejects_debuggable_and_wrong_signer(self):
        with patch.dict(os.environ,{signer.CERT:"a"*64},clear=False):
            with patch.object(signer.subprocess,"run",return_value=subprocess.CompletedProcess([],0,"Signer #1 certificate SHA-256 digest: "+"b"*64,"")):
                with self.assertRaises(ValueError): signer.verify(Path("fake.apk"),"fake-signer","fake-analyzer")
            cert=subprocess.CompletedProcess([],0,"Signer #1 certificate SHA-256 digest: "+"a"*64,"")
            with patch.object(signer.subprocess,"run",side_effect=[cert,subprocess.CompletedProcess([],0,"true","")]):
                with self.assertRaises(ValueError): signer.verify(Path("fake.apk"),"fake-signer","fake-analyzer")
            with patch.object(signer.subprocess,"run",side_effect=[cert,subprocess.CompletedProcess([],0,"false","")]):
                signer.verify(Path("fake.apk"),"fake-signer","fake-analyzer")
if __name__ == "__main__":
    unittest.main()
