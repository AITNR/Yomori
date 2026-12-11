"""Sign an adaptation payload with the maintainer's P-256 key using OpenSSL."""

import argparse
import base64
import hashlib
import json
import os
import subprocess
import tempfile
from pathlib import Path


CONTEXT = b"Yomori script adaptation payload v1\n"
ICON_CONTEXT = b"Yomori script adaptation icons v1\n"


def openssl(*args, data=None):
    return subprocess.run(["openssl", *args], input=data, stdout=subprocess.PIPE, check=True).stdout


def sign(payload, private_key, expected_public_key, context=CONTEXT):
    with tempfile.TemporaryDirectory(prefix="yomori-adaptation-sign-") as directory:
        folder = Path(directory)
        private = folder / "private.pem"
        with os.fdopen(os.open(private, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "wb") as stream:
            stream.write(private_key)
        public = openssl("pkey", "-in", str(private), "-pubout", "-outform", "DER")
        if public != expected_public_key:
            raise ValueError("签名私钥与客户端公钥不匹配")

        signed_bytes = context + payload
        signature = openssl("dgst", "-sha256", "-sign", str(private), data=signed_bytes)
        public_file = folder / "public.pem"
        signature_file = folder / "signature.der"
        public_file.write_bytes(openssl("pkey", "-pubin", "-inform", "DER", data=public))
        signature_file.write_bytes(signature)
        openssl("dgst", "-sha256", "-verify", str(public_file), "-signature", str(signature_file), data=signed_bytes)

    key_id = hashlib.sha256(public).hexdigest()[:16]
    encoded = base64.b64encode(signature)
    return (b'{\n  "keyId": "' + key_id.encode("ascii") + b'",\n  "signature": "' + encoded
            + b'",\n  "payload": ' + payload + b'\n}\n')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("payload", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--icons", action="store_true")
    args = parser.parse_args()
    payload = args.payload.read_bytes().strip(b" \t\r\n")
    if not isinstance(json.loads(payload), dict):
        raise ValueError("签名数据需要是 JSON 对象")

    key = os.environ["YOMORI_ADAPTATION_SIGNING_KEY"].encode("utf-8")
    public = base64.b64decode(os.environ["YOMORI_ADAPTATION_PUBLIC_KEY"].strip(), validate=True)
    package = sign(payload, key, public, ICON_CONTEXT if args.icons else CONTEXT)
    if len(package) > 1024 * 1024:
        raise ValueError("签名适配包超过 1 MiB")
    args.output.write_bytes(package)


if __name__ == "__main__":
    main()
