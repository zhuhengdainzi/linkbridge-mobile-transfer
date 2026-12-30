"""Configure a generated Flutter Android project for the owner's stable release key.

Only run on an explicitly authorized release runner. No private key is part of
source control. The only persistent key copy is the owner's private keystore /
repository secret. The signing file is temporary and the password comes only
from environment variables in the build step.
"""
from __future__ import annotations
import argparse
import base64
import hashlib
import os
from pathlib import Path
import re
import subprocess

KEY_ALIAS = "linkbridge-release"
B64 = "LINKBRIDGE_ANDROID_KEYSTORE_B64"
PASSWORD = "LINKBRIDGE_ANDROID_KEYSTORE_PASSWORD"
PATH_ENV = "LINKBRIDGE_ANDROID_KEYSTORE_PATH"
CERT = "LINKBRIDGE_ANDROID_CERT_SHA256"
OLD = """    buildTypes {
        release {
            // TODO: Add your own signing config for the release build.
            // Signing with the debug keys for now, so `flutter run --release` works.
            signingConfig = signingConfigs.getByName("debug")
        }
    }"""
NEW = """    signingConfigs {
        create("linkbridgeRelease") {
            storeType = "PKCS12"
            storeFile = file(requireNotNull(System.getenv("LINKBRIDGE_ANDROID_KEYSTORE_PATH")))
            storePassword = requireNotNull(System.getenv("LINKBRIDGE_ANDROID_KEYSTORE_PASSWORD"))
            keyAlias = "linkbridge-release"
            keyPassword = requireNotNull(System.getenv("LINKBRIDGE_ANDROID_KEYSTORE_PASSWORD"))
        }
    }
    buildTypes {
        release {
            signingConfig = signingConfigs.getByName("linkbridgeRelease")
        }
    }"""

def expected_cert() -> str:
    value = os.environ.get(CERT, "").lower().replace(":", "").strip()
    if not re.fullmatch(r"[0-9a-f]{64}", value):
        raise ValueError("Missing or invalid expected release certificate fingerprint")
    return value

def configure_gradle(path: Path) -> None:
    source = path.read_text(encoding="utf-8")
    if source.count(OLD) != 1 or NEW in source:
        raise ValueError("Unexpected Flutter Android signing template; review explicitly")
    path.write_text(source.replace(OLD, NEW), encoding="utf-8")

def prepare(keystore: Path, gradle: Path) -> None:
    expected = expected_cert()
    encoded = os.environ.get(B64, "")
    if not encoded or not os.environ.get(PASSWORD):
        raise ValueError("Missing owner release signing secrets; refusing debug fallback")
    try:
        key_bytes=base64.b64decode(encoded, validate=True)
    except Exception:
        raise ValueError("Invalid release keystore data") from None
    if not key_bytes or len(key_bytes) > 256 * 1024:
        raise ValueError("Invalid release keystore size")
    # Exclusive create: never overwrite an unrelated file / symlink.
    fd=os.open(keystore, os.O_WRONLY|os.O_CREAT|os.O_EXCL, 0o600)
    try:
        with os.fdopen(fd, "wb") as output:
            output.write(key_bytes)
        # keytool reads the password from environment. Never output its command
        # output or errors that might disclose credential-adjacent information.
        export = subprocess.run(
            ["keytool", "-exportcert", "-storetype", "PKCS12", "-keystore",
             str(keystore), "-storepass:env", PASSWORD, "-alias", KEY_ALIAS],
            check=False, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        )
        if export.returncode:
            raise ValueError("Release keystore did not open or owner alias is missing")
        if hashlib.sha256(export.stdout).hexdigest() != expected:
            raise ValueError("Release keystore signer differs from pinned certificate")
        configure_gradle(gradle)
    except Exception:
        keystore.unlink(missing_ok=True)
        raise
    print("Owner release signing configuration and certificate verified.")

def verify(apk: Path, apksigner: str, apkanalyzer: str) -> None:
    run=subprocess.run([apksigner,"verify","--verbose","--print-certs",str(apk)],capture_output=True,text=True)
    if run.returncode:
        raise ValueError("APK signature verification failed")
    fingerprints=re.findall(r"^Signer #\d+ certificate SHA-256 digest:\s*([0-9a-fA-F]{64})\s*$",run.stdout,re.MULTILINE)
    if [x.lower() for x in fingerprints] != [expected_cert()]:
        raise ValueError("APK signer differs from pinned certificate")
    debug=subprocess.run([apkanalyzer,"manifest","debuggable",str(apk)],capture_output=True,text=True)
    if debug.returncode or debug.stdout.strip().lower()!="false":
        raise ValueError("APK AndroidManifest is debuggable or could not be verified")
    print("Release APK signature and non-debuggable manifest verified.")

def main() -> None:
    cli=argparse.ArgumentParser()
    sub=cli.add_subparsers(dest="action",required=True)
    prep=sub.add_parser("prepare")
    prep.add_argument("--keystore",type=Path,required=True)
    prep.add_argument("--gradle",type=Path,default=Path("android/app/build.gradle.kts"))
    check=sub.add_parser("verify")
    check.add_argument("--apk",type=Path,required=True)
    check.add_argument("--apksigner",required=True)
    check.add_argument("--apkanalyzer",required=True)
    args=cli.parse_args()
    try:
        if args.action=="prepare":
            prepare(args.keystore,args.gradle)
        else:
            verify(args.apk,args.apksigner,args.apkanalyzer)
    except (ValueError,OSError,subprocess.SubprocessError):
        # Deliberately suppress underlying secret-bearing tool output.
        raise SystemExit("Release signing or verification failed. No unsigned/debug fallback.")
if __name__=="__main__":
    main()
