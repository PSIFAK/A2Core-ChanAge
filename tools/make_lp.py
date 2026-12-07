"""Build the client's -lp: launch-parameter blob and a local NetworkConfig.ini.

The AION2 client (AION2_5.3.2.0.exe) reads startup options from a single
encrypted command-line argument:

    AION2_5.3.2.0.exe -lp:<base64>

<base64> decodes to AES-256-ECB ciphertext (PKCS7 padding) of an ASCII string
of "Key=Value" pairs joined by "&". The AES key is the literal ASCII string
"LaunchParameterMakingKeyforAion2" (32 bytes), hard-coded in the client
(sub_142C74190; decrypt path sub_143FDAA50 / sub_143FDB330, AES-NI or table).

Only ServerListType != 0 and != 2 makes the client read
Aion2\\Config\\NetworkConfig.ini and honour -LoginServerKey: (sub_149892550),
so this writes -lp: with ServerListType=1 and a matching NetworkConfig.ini that
points the default login server at 127.0.0.1:<port>.

This is a research/offline convenience: the local server already redirects the
client through the platform policy (LoginServerIP), so -lp: is usually not
needed. Outputs go under research/local/, which is gitignored.

    python tools/make_lp.py                 # default 127.0.0.1:3700, writes files
    python tools/make_lp.py --ip 127.0.0.1 --port 3700
    python tools/make_lp.py --pairs "ServerListType=1&GamePlatformType=0"
    python tools/make_lp.py --decode <base64>   # inspect an existing -lp: blob
"""
import argparse
import base64
import ctypes
from ctypes import wintypes as w
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "research/local/client-lp"
KEY = b"LaunchParameterMakingKeyforAion2"  # sub_142C74190, 32 bytes = AES-256
# Name of the single server entry; matches -LoginServerKey:<this>.
ENTRY_NAME = "DEFAULT"
# NetworkConfig.ini layout, reverse-engineered from the client's reader:
#   sub_149892550  reads the three list sections (Internal/External/Personal)
#                  and the [DefaultServer] section's default-name keys.
#   sub_149893470  enumerates each key in a list section as one server entry.
#   sub_149893130  splits the entry VALUE on the first comma: left = "IP:Port"
#                  (stored at entry+16), right = wtoi()'d number (entry+32).
# So each list line is  <EntryName>=<IP:Port>,<id>  and [DefaultServer] names
# which entry is the default via DefaultLoginServer / DefaultPurpleLoginServer.
# (The engine appends "_Global" to each section name internally; the file uses
#  the plain [Section] headers below.)
LIST_SECTIONS = ["InternalLoginServerList", "ExternalLoginServerList", "PersonalLoginServerList"]
DEFAULT_KEYS = ["DefaultLoginServer", "DefaultPurpleLoginServer"]


class AesEcb:
    """AES-256-ECB with no CNG padding (we do PKCS7 ourselves), via Windows CNG."""

    def __init__(self, key):
        if len(key) != 32:
            raise ValueError("AES-256 needs a 32-byte key")
        void = ctypes.c_void_p
        self.lib = ctypes.WinDLL("bcrypt")
        specs = {
            "BCryptOpenAlgorithmProvider": [ctypes.POINTER(void), w.LPCWSTR, w.LPCWSTR, w.ULONG],
            "BCryptSetProperty": [void, w.LPCWSTR, void, w.ULONG, w.ULONG],
            "BCryptGetProperty": [void, w.LPCWSTR, void, w.ULONG, ctypes.POINTER(w.ULONG), w.ULONG],
            "BCryptGenerateSymmetricKey": [void, ctypes.POINTER(void), void, w.ULONG, void, w.ULONG, w.ULONG],
            "BCryptEncrypt": [void, void, w.ULONG, void, void, w.ULONG, void, w.ULONG, ctypes.POINTER(w.ULONG), w.ULONG],
            "BCryptDecrypt": [void, void, w.ULONG, void, void, w.ULONG, void, w.ULONG, ctypes.POINTER(w.ULONG), w.ULONG],
            "BCryptDestroyKey": [void],
            "BCryptCloseAlgorithmProvider": [void, w.ULONG],
        }
        for name, args in specs.items():
            fn = getattr(self.lib, name)
            fn.argtypes = args
            fn.restype = w.LONG
        self.algorithm = void()
        self._check(self.lib.BCryptOpenAlgorithmProvider(ctypes.byref(self.algorithm), "AES", None, 0))
        mode = ctypes.create_unicode_buffer("ChainingModeECB")
        self._check(self.lib.BCryptSetProperty(self.algorithm, "ChainingMode", mode, ctypes.sizeof(mode), 0))
        size, got = w.ULONG(), w.ULONG()
        self._check(self.lib.BCryptGetProperty(self.algorithm, "ObjectLength", ctypes.byref(size),
                                               ctypes.sizeof(size), ctypes.byref(got), 0))
        self.object_size = size.value
        self.handle = void()
        self.state = ctypes.create_string_buffer(self.object_size)
        secret = ctypes.create_string_buffer(key, len(key))
        self._check(self.lib.BCryptGenerateSymmetricKey(self.algorithm, ctypes.byref(self.handle),
                                                        self.state, self.object_size, secret, len(key), 0))

    @staticmethod
    def _check(status):
        if status < 0:
            raise OSError(f"Windows CNG error 0x{status & 0xffffffff:08x}")

    def _run(self, fn, data):
        src = ctypes.create_string_buffer(data, len(data))
        dst = ctypes.create_string_buffer(len(data))
        got = w.ULONG()
        self._check(fn(self.handle, src, len(data), None, None, 0, dst, len(data), ctypes.byref(got), 0))
        return dst.raw[:got.value]

    def encrypt(self, data):
        return self._run(self.lib.BCryptEncrypt, data)

    def decrypt(self, data):
        return self._run(self.lib.BCryptDecrypt, data)

    def close(self):
        if self.handle:
            self.lib.BCryptDestroyKey(self.handle)
            self.handle = ctypes.c_void_p()
        if self.algorithm:
            self.lib.BCryptCloseAlgorithmProvider(self.algorithm, 0)
            self.algorithm = ctypes.c_void_p()


def pkcs7(data):
    pad = 16 - (len(data) % 16)
    return data + bytes([pad]) * pad


def unpad(data):
    pad = data[-1]
    if not 1 <= pad <= 16 or data[-pad:] != bytes([pad]) * pad:
        return data  # not PKCS7-padded; return as-is
    return data[:-pad]


def encode_lp(pairs):
    aes = AesEcb(KEY)
    try:
        blob = base64.b64encode(aes.encrypt(pkcs7(pairs.encode("ascii")))).decode("ascii")
        roundtrip = unpad(aes.decrypt(base64.b64decode(blob))).decode("ascii")
    finally:
        aes.close()
    if roundtrip != pairs:
        raise RuntimeError(f"round-trip mismatch: {roundtrip!r} != {pairs!r}")
    return blob


def decode_lp(blob):
    aes = AesEcb(KEY)
    try:
        return unpad(aes.decrypt(base64.b64decode(blob))).decode("ascii", "replace")
    finally:
        aes.close()


def network_config(ip, port):
    address = f"{ip}:{port}"
    lines = []
    for section in LIST_SECTIONS:
        lines.append(f"[{section}]")
        lines.append(f"{ENTRY_NAME}={address},1")
        lines.append("")
    lines.append("[DefaultServer]")
    for key in DEFAULT_KEYS:
        lines.append(f"{key}={ENTRY_NAME}")
    lines.append("")
    return "\r\n".join(lines)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--ip", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=3700)
    parser.add_argument("--pairs", help="override the full -lp: key=value&... string")
    parser.add_argument("--exe", default=r"F:\SteamLibrary\steamapps\common\AION2\Aion2\Binaries\Win64\AION2_5.3.2.0.exe")
    parser.add_argument("--decode", metavar="BASE64", help="decode an existing -lp: blob and exit")
    parser.add_argument("--output", type=Path, default=OUTPUT)
    args = parser.parse_args(argv)

    if args.decode:
        print(decode_lp(args.decode))
        return

    pairs = args.pairs or "ServerListType=1"
    blob = encode_lp(pairs)
    args.output.mkdir(parents=True, exist_ok=True)

    (args.output / "NetworkConfig.ini").write_text(network_config(args.ip, args.port), encoding="utf-8")
    exe = Path(args.exe)
    config_dir = exe.parents[2] / "Config"  # ...\Aion2\Config
    bat = "\r\n".join([
        "@echo off",
        "rem Launch AION2 pointed at a local login server via -lp: (ServerListType=1) + NetworkConfig.ini.",
        "rem Generated by tools/make_lp.py; the -lp: blob is AES-256-ECB of \"%s\"." % pairs,
        f'set "EXE={exe}"',
        f'set "CONFIGDIR={config_dir}"',
        'if not exist "%CONFIGDIR%" mkdir "%CONFIGDIR%"',
        f'copy /Y "%~dp0NetworkConfig.ini" "%CONFIGDIR%\\NetworkConfig.ini" >nul',
        f'start "" "%EXE%" -lp:{blob} -LoginServerKey:DEFAULT',
        "",
    ])
    (args.output / "launch-local.bat").write_text(bat, encoding="utf-8")

    print(f"pairs        : {pairs}")
    print(f"login server : {args.ip}:{args.port}")
    print(f"-lp: blob     : {blob}")
    print(f"round-trip   : OK")
    print(f"written      : {args.output / 'NetworkConfig.ini'}")
    print(f"               {args.output / 'launch-local.bat'}")
    print(f"config target: {config_dir / 'NetworkConfig.ini'}")


if __name__ == "__main__":
    main()
