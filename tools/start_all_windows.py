"""Helpers for start-all.cmd on Windows (also runnable on Linux for smoke checks)."""
from __future__ import annotations

import argparse
import base64
import json
import os
import shutil
import socket
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT / 'tools') not in sys.path:
    sys.path.insert(0, str(ROOT / 'tools'))

from postgres_dev import HOME, PORT  # noqa: E402
from run_account_server import host_environment  # noqa: E402
from run_game_chain import (  # noqa: E402
    BOOTSTRAP_PORT,
    FIXTURES,
    KEY_FIXTURES,
    geolocation_response,
)
from stop_file import clear_stop_file  # noqa: E402

RUNTIME = ROOT / '.start-all' / 'runtime'
SESSION = ROOT / '.start-all' / 'session.json'
HOST_DLL = ROOT / 'server' / 'Aion.Host' / 'bin' / 'Debug' / 'net11.0' / 'Aion.Host.dll'
DEFAULT_POLICY = FIXTURES / 'policy-login-route-20261009-1230'
CHAT_PORT = 8091
ACCOUNT_PORT = 8780
NATIVE_HTTP_PORT = 8781


def _msg(text: str) -> None:
    print(text, flush=True)


def check_dotnet() -> int:
    try:
        result = subprocess.run(['dotnet', '--version'], capture_output=True, text=True, check=False, timeout=30)
    except FileNotFoundError:
        _msg('[ERROR] .NET SDK not found. Install the .NET 11 SDK: https://dotnet.microsoft.com/download/dotnet/11.0')
        _msg('  Open a new terminal after installing.')
        return 1
    version = (result.stdout or result.stderr or '').strip().splitlines()[0] if result.returncode == 0 else ''
    major = version.split('.')[0]
    if not (major.isdigit() and int(major) >= 11):
        _msg(f'[ERROR] .NET SDK 11.x or newer required, found: {version or "unknown"}')
        _msg('  Install the .NET 11 SDK: https://dotnet.microsoft.com/download/dotnet/11.0')
        _msg('  Open a new terminal after installing.')
        return 1
    return 0


def check_node() -> int:
    """The Aion.Host build runs `npm ci` / `npm run build` for web/ unless AION_SKIP_WEB=1."""
    if os.environ.get('AION_SKIP_WEB', '').lower() in ('1', 'true', 'yes'):
        return 0
    missing = [tool for tool in ('node', 'npm') if shutil.which(tool) is None]
    if missing:
        _msg(f'[ERROR] {" and ".join(missing)} not found on PATH (needed to build the web pages of Aion.Host).')
        _msg('  Install Node.js LTS (includes npm): https://nodejs.org/')
        _msg('  Open a new terminal after installing, then run start-all.cmd again.')
        return 1
    return 0


def check_python() -> int:
    if sys.version_info < (3, 11):
        _msg(f'[ERROR] Python 3.11+ required, found: {sys.version.split()[0]}')
        return 1
    return 0


def check_postgres_files() -> int:
    archive = HOME / 'postgresql-18.6-1-windows-x64-binaries.zip'
    initdb = HOME / 'pgsql' / 'bin' / 'initdb.exe'
    if os.name == 'nt' and not initdb.exists() and not archive.exists():
        _msg('[ERROR] No dev PostgreSQL: put the zip into')
        _msg(f'  {archive}')
        _msg('  or install PostgreSQL and set AION_PG_BIN.')
        return 1
    return 0


RELEASE_URL = 'https://github.com/Artezianec/A2Core-ChanAge/releases/tag/v1.0.1'
DATA_ARCHIVE = 'aion-server-data.tar.gz'
LOCAL = ROOT / 'research' / 'local'
# Archive folder -> local folders the Windows stack reads (run_game_chain, Terrain/NavMesh.Locate, catalog tools).
ARCHIVE_LAYOUT = {
    'bootstrap/keys': ['bootstrap-fixtures/rsa-candidate-20261009'],
    'bootstrap/policy': ['bootstrap-fixtures/policy-login-route-20261009-1230', 'bootstrap-fixtures/policy-lime-20261014'],
    'ncguard': ['ncguard'],
    'game-catalog-v2': ['game-catalog-v2'],
    'terrain': ['terrain'],
    'navmesh': ['navmesh'],
    'wardrobe': ['wardrobe'],
}


def find_data_archive() -> Path | None:
    for candidate in (ROOT / 'data' / DATA_ARCHIVE, ROOT / DATA_ARCHIVE):
        if candidate.is_file():
            return candidate
    return None


def _extract(archive: Path, target: Path) -> None:
    target.mkdir(parents=True, exist_ok=True)
    tar = shutil.which('tar')
    if tar:
        result = subprocess.run([tar, '-xzf', str(archive), '-C', str(target)], check=False)
        if result.returncode == 0:
            return
        _msg('[WARNING] tar.exe failed; falling back to Python tarfile.')
    import tarfile
    with tarfile.open(archive, 'r:gz') as handle:
        try:
            handle.extractall(target, filter='data')
        except TypeError:
            handle.extractall(target)


def install_server_data(archive: Path, local: Path = LOCAL) -> list[Path]:
    """Unpack the release data archive into research/local; return the folders written."""
    staging = local / '.server-data-extract'
    if staging.exists():
        shutil.rmtree(staging)
    _extract(archive, staging)
    written = []
    try:
        for source_name, targets in ARCHIVE_LAYOUT.items():
            source = staging / source_name
            if not source.is_dir():
                continue
            for target_name in targets:
                target = local / target_name
                shutil.copytree(source, target, dirs_exist_ok=True)
                written.append(target)
    finally:
        shutil.rmtree(staging, ignore_errors=True)
    return written


def _missing_fixtures() -> list[str]:
    missing = []
    for path in (DEFAULT_POLICY / 'app-policy.json', KEY_FIXTURES / 'app-key.json'):
        if not path.is_file():
            missing.append(str(path))
    return missing


def check_fixtures() -> int:
    missing = _missing_fixtures()
    if missing:
        archive = find_data_archive()
        if archive:
            _msg(f'Platform bootstrap fixtures are missing; unpacking {archive} ...')
            try:
                for path in install_server_data(archive):
                    _msg(f'  -> {path}')
            except Exception as error:
                _msg(f'[ERROR] Could not unpack {archive}: {error}')
                return 1
            missing = _missing_fixtures()
    if missing:
        _msg('[ERROR] Platform bootstrap fixtures (8087) are missing:')
        for path in missing:
            _msg(f'  {path}')
        _msg(f'  Download {DATA_ARCHIVE} from the release page (Assets):')
        _msg(f'    {RELEASE_URL}')
        _msg(f'  and put it into {ROOT / "data" / DATA_ARCHIVE} (or the repository root), then run start-all.cmd again.')
        return 1
    return 0


def find_ncguard_fixture() -> Path | None:
    if os.environ.get('AION_SKIP_NCGUARD', '').lower() in ('1', 'true', 'yes'):
        return None
    explicit = os.environ.get('AION_NCGUARD_FIXTURE')
    if explicit:
        path = Path(explicit)
        return path if path.is_file() else None
    candidates = sorted(ROOT.glob('research/local/**/fixture.json'))
    for path in candidates:
        if 'ncguard' in str(path).lower():
            return path
    return None


def postgres_up() -> int:
    import postgres_dev

    try:
        if not (HOME / 'credentials.json').exists():
            postgres_dev.setup()
        else:
            postgres_dev.start()
            postgres_dev.migrate()
        postgres_dev.ensure_game_data(log=_msg, force=True)
    except Exception as error:
        _msg(f'[ERROR] PostgreSQL: {error}')
        return 1
    _msg(f'PostgreSQL ready: 127.0.0.1:{PORT}, database aion.')
    return 0


def write_env_file(path: Path, env: dict[str, str]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    lines = []
    for key, value in env.items():
        if any(ch in value for ch in ('\r', '\n', '\0')):
            raise ValueError(f'Unsafe env value for {key}')
        lines.append(f'{key}={value}')
    path.write_text('\n'.join(lines) + '\n', encoding='utf-8')


def _playtest_debug_env() -> dict[str, str]:
    if os.environ.get('AION_PLAYTEST_DEBUG', '').lower() not in ('1', 'true', 'yes'):
        return {}
    root = ROOT.resolve()
    logs = root / 'research' / 'local' / 'logs'
    return {
        'Aion__Debug__Enabled': 'true',
        'Aion__Debug__LogDirectory': str(logs),
        'Aion__World__MapEventAskNpcProximityFallback': 'true',
    }


def native_host_env(runtime_dir: Path) -> dict[str, str]:
    credentials = json.loads((HOME / 'credentials.json').read_text(encoding='utf-8'))
    runtime_dir.mkdir(parents=True, exist_ok=True)
    env = host_environment(credentials, port=NATIVE_HTTP_PORT)
    env['ASPNETCORE_ENVIRONMENT'] = 'Development'
    env.update({
        'Aion__Native__LoginPort': '3700',
        'Aion__Native__GamePort': '13328',
        'Aion__Native__Logins': 'accounts',
        'Aion__Native__IntroCharacter': 'false',
        'Aion__Native__CharacterLevel': '1',
        'Aion__ChatPort': str(CHAT_PORT),
        'Aion__Native__TraceDirectory': str(runtime_dir.resolve()),
        'Aion__Platform__Port': str(BOOTSTRAP_PORT),
        'Aion__Platform__FixtureDirectory': str(KEY_FIXTURES.resolve()),
        'Aion__Platform__PolicyFile': str((DEFAULT_POLICY / 'app-policy.json').resolve()),
        'Aion__Platform__RequestLog': str((runtime_dir / 'bootstrap-requests.jsonl').resolve()),
        'Aion__Platform__NccrMode': 'Json',
        # The launcher writes this file before every token launch (no Steam): the host redeems its
        # launch authorization into the client's game ticket on authn_token.
        'Aion__Platform__LaunchAuthorizationFile': str((runtime_dir / 'launch-authorization.json').resolve()),
    })
    if os.environ.get('AION_HOSTSFREE', '').lower() in ('1', 'true', 'yes'):
        # Keep api_gate/login on plain http://address:port for a client patched to honour the config URL,
        # so the code-less policy is not forced onto api.g.nc.com (no hosts, no MITM for api_gate/login).
        env['Aion__Platform__ApiGatePlainHttp'] = 'true'
    env.pop('Aion__ChatDevelopmentLogins', None)
    geolocation = runtime_dir / 'geolocation-response.json'
    geolocation.write_text(json.dumps(geolocation_response('59.9139,10.7522,NO')), encoding='utf-8')
    env['Aion__Platform__GeolocationFile'] = str(geolocation.resolve())
    env.update(_playtest_debug_env())
    env.update({
        'Aion__Database__MigrateOnStartup': 'true',
        'Aion__Database__Tool': str((ROOT / 'tools/postgres_dev.py').resolve()),
        'Aion__Database__PgHome': str(HOME.resolve()),
    })
    return env


def ncguard_host_env(runtime_dir: Path, fixture: Path) -> dict[str, str]:
    runtime_dir.mkdir(parents=True, exist_ok=True)
    stop_file = runtime_dir / 'ncguard-stop'
    clear_stop_file(stop_file)
    # The native host plus the NCGuard TLS sink in one process: the Steam client reads its settings from
    # mobileappconfig.g.nc.com on 443, and the sink hands those requests to the platform bootstrap only
    # when both run in the same process (Program.cs); a separate sink answers 404 (NP:1706:...:404).
    env = {
        **native_host_env(runtime_dir),
        # Per-connection journal of the native ports (research/local/logs/flow-*.log): exception text included.
        'AION_FLOW_LOG': '1',
        'Aion__NcGuard__Port': '443',
        'Aion__NcGuard__FixtureFile': str(fixture.resolve()),
        'Aion__NcGuard__DataDirectory': str((runtime_dir / 'ncguard-state').resolve()),
        'Aion__NcGuard__Capture': 'false',
        # Launcher-started clients redirect their DNS in-process (A2Core.Redirect.dll), so the host must not
        # edit the hosts file at all. AION_MINIMAL_HOSTS opts back into a short block for manual runs.
        'Aion__NcGuard__RewriteHosts': 'false',
        'Aion__NcGuard__StopFile': str(stop_file.resolve()),
        'Aion__NcGuard__NccrMode': 'Json',
    }
    if os.environ.get('AION_MINIMAL_HOSTS', '').lower() in ('1', 'true', 'yes'):
        # Minimal-hosts login: keep api_gate/login/config/chat/nccr on localhost (patch + policy), and
        # redirect ONLY the NProtect/anti-cheat hosts that are baked into the packed SDK and so cannot be
        # reached any other way. The sink answers them on 443; RewriteHosts writes just this short list
        # (restored on stop). mobileappconfig*/api.g.nc.com are deliberately left out.
        env['Aion__Platform__ApiGatePlainHttp'] = 'true'
        env['Aion__NcGuard__RewriteHosts'] = 'true'
        minimal_hosts = ['sdk.gpa.ncsoft.com', 'stun.gpa.ncsoft.com', 'bladnoch.ncsoft.com',
                         'lagavulin.ncsoft.com', 'atp-json.ncsoft.com']
        for index, host in enumerate(minimal_hosts):
            env[f'Aion__NcGuard__Hosts__{index}'] = host
    return env


def _port_is_open(port: int, host: str = '127.0.0.1') -> bool:
    with socket.socket() as probe:
        probe.settimeout(0.3)
        try:
            probe.connect((host, port))
            return True
        except OSError:
            return False


def wait_port_closed(port: int, timeout: float = 8.0) -> bool:
    """Return True once nothing is listening on *port*, or False on timeout."""
    deadline = time.monotonic() + timeout
    while _port_is_open(port):
        if time.monotonic() >= deadline:
            return False
        time.sleep(0.2)
    return True


def wait_ports(ports: list[int], timeout: float) -> int:
    deadline = time.monotonic() + timeout
    pending = set(ports)
    while pending and time.monotonic() < deadline:
        ready = set()
        for port in pending:
            with socket.socket() as probe:
                probe.settimeout(0.5)
                try:
                    probe.connect(('127.0.0.1', port))
                    ready.add(port)
                except OSError:
                    pass
        pending -= ready
        if pending:
            time.sleep(0.4)
    if pending:
        _msg('[ERROR] Timed out waiting for ports: ' + ', '.join(str(p) for p in sorted(pending)))
        return 1
    return 0


def write_launch_scripts(runtime_dir: Path) -> bool:
    """Write .cmd helpers under runtime_dir; return True if the host also serves NCGuard (443)."""
    runtime_dir.mkdir(parents=True, exist_ok=True)
    native_env = native_host_env(runtime_dir)
    write_env_file(runtime_dir / 'native-host.env', native_env)
    host_dir = HOST_DLL.parent
    native_cmd = runtime_dir / 'start-native.cmd'
    # No separate NCGuard window: with a fixture the native host itself runs elevated with the sink.
    (runtime_dir / 'start-ncguard.cmd').unlink(missing_ok=True)
    ncguard = find_ncguard_fixture()
    if ncguard:
        write_env_file(runtime_dir / 'ncguard-host.env', ncguard_host_env(runtime_dir, ncguard))
        native_cmd.write_text(
            '@echo off\r\n'
            'chcp 65001>nul\r\n'
            f'cd /d "{ROOT}"\r\n'
            'echo [A2Core] Login 3700, Game 13328, Bootstrap 8087, Chat 8091 + NCGuard TLS 443 (UAC required).\r\n'
            f'python tools\\start_all_windows.py launch-ncguard "{runtime_dir.as_posix()}"\r\n'
            'if errorlevel 1 echo The game host did not start.\r\n'
            'echo Log: .start-all/runtime/ncguard-elevated/host.log\r\n'
            'pause\r\n',
            encoding='utf-8',
        )
        return True
    (runtime_dir / 'ncguard-host.env').unlink(missing_ok=True)
    native_cmd.write_text(
        '@echo off\r\n'
        'chcp 65001>nul\r\n'
        f'cd /d "{host_dir}"\r\n'
        'for /f "usebackq tokens=1* delims==" %%A in ("%~dp0native-host.env") do set "%%A=%%B"\r\n'
        'echo [A2Core] Login 3700, Game 13328, Bootstrap 8087, Chat 8091 (accounts).\r\n'
        'dotnet Aion.Host.dll\r\n',
        encoding='utf-8',
    )
    return False


def launch_ncguard(runtime_dir: Path) -> int:
    fixture = find_ncguard_fixture()
    if not fixture:
        _msg('[WARNING] NCGuard fixture not found.')
        return 2
    if not HOST_DLL.is_file():
        _msg('[ERROR] Build Aion.Host first (dotnet build).')
        return 1
    runtime_dir = runtime_dir.resolve()
    env = ncguard_host_env(runtime_dir, fixture)
    clear_stop_file(Path(env['Aion__NcGuard__StopFile']))
    try:
        from elevated_dotnet_host import start_elevated_host
    except ImportError:
        from tools.elevated_dotnet_host import start_elevated_host
    try:
        start_elevated_host(HOST_DLL, env, runtime_dir / 'ncguard-elevated')
    except RuntimeError as error:
        _msg(f'[ERROR] NCGuard: {error}')
        return 1
    if wait_ports([443], 60):
        return 1
    _msg('Game host with NCGuard is listening on 127.0.0.1:443 (elevated). Log: .start-all/runtime/ncguard-elevated/host.log')
    return 0


def write_session(*, ncguard: bool) -> None:
    SESSION.parent.mkdir(parents=True, exist_ok=True)
    SESSION.write_text(json.dumps({
        'account_port': ACCOUNT_PORT,
        'native_http_port': NATIVE_HTTP_PORT,
        'login_port': 3700,
        'game_port': 13328,
        'bootstrap_port': BOOTSTRAP_PORT,
        'chat_port': CHAT_PORT,
        'ncguard_port': 443 if ncguard else None,
    }, indent=2), encoding='utf-8')


def load_session() -> dict:
    if not SESSION.is_file():
        return {}
    return json.loads(SESSION.read_text(encoding='utf-8'))


def stop_listeners(session: dict, *, stop_wait: float = 45.0) -> None:
    ports = [session.get('account_port'), session.get('native_http_port'),
             session.get('login_port'), session.get('game_port'),
             session.get('bootstrap_port'), session.get('chat_port')]
    ncguard_port = session.get('ncguard_port')
    if ncguard_port:
        ports.append(ncguard_port)
    ports = sorted({p for p in ports if isinstance(p, int)})
    for port in ports:
        _kill_port_listeners(port)
    # The elevated game host (native ports + NCGuard 443) cannot be killed from a non-elevated shell.
    # Touch the stop file it polls and wait for its ports to close (it saves the world first), then
    # remove the file so the next start-all is not shut down by the leftover.
    stop_file = RUNTIME / 'ncguard-stop'
    if not stop_file.parent.exists():
        return
    stop_file.touch(exist_ok=True)
    deadline = time.monotonic() + stop_wait
    remaining = [p for p in ports if not wait_port_closed(p, timeout=max(0.5, deadline - time.monotonic()))]
    clear_stop_file(stop_file)
    if not remaining:
        return
    _msg(f'[WARNING] Ports {remaining} are still in use after the stop signal; stopping the elevated host (UAC)...')
    _kill_port_listeners_elevated(remaining)
    still = [p for p in remaining if not wait_port_closed(p, timeout=10)]
    if still:
        _msg(f'[ERROR] Ports {still} are still in use. Stop the dotnet process in Task Manager (as administrator).')
    else:
        _msg('  Stopped. It was killed, so check that the hosts file has no leftover A2Core block.')


def _kill_port_listeners_elevated(ports: list[int]) -> None:
    if os.name != 'nt' or not ports:
        return
    script = (
        f"$ports=@({','.join(str(p) for p in ports)}); "
        "Get-NetTCPConnection -LocalPort $ports -State Listen -ErrorAction SilentlyContinue | "
        "Select-Object -ExpandProperty OwningProcess -Unique | "
        "ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }"
    )
    encoded = base64.b64encode(script.encode('utf-16-le')).decode('ascii')
    command = ("Start-Process powershell.exe -Verb RunAs -Wait -WindowStyle Hidden "
               f"-ArgumentList '-NoProfile -EncodedCommand {encoded}'")
    subprocess.run(['powershell', '-NoProfile', '-Command', command], check=False)


def _kill_port_listeners(port: int) -> None:
    if os.name != 'nt':
        return
    script = (
        f"$p={port}; "
        "Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue | "
        "Select-Object -ExpandProperty OwningProcess -Unique | "
        "ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }"
    )
    subprocess.run(['powershell', '-NoProfile', '-Command', script], check=False)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)
    sub.add_parser('check')
    sub.add_parser('postgres-up')
    write_native = sub.add_parser('write-native-env')
    write_native.add_argument('runtime_dir', type=Path, nargs='?', default=RUNTIME)
    write_nc = sub.add_parser('write-ncguard-env')
    write_nc.add_argument('runtime_dir', type=Path, nargs='?', default=RUNTIME)
    wait = sub.add_parser('wait-ports')
    wait.add_argument('ports', type=int, nargs='+')
    wait.add_argument('--timeout', type=float, default=120.0)
    session = sub.add_parser('write-session')
    session.add_argument('--ncguard', action='store_true')
    sub.add_parser('prepare-launch')
    launch_nc = sub.add_parser('launch-ncguard')
    launch_nc.add_argument('runtime_dir', type=Path, nargs='?', default=RUNTIME)
    sub.add_parser('stop-servers')
    args = parser.parse_args(argv)

    if args.command == 'check':
        code = check_python() or check_dotnet() or check_node() or check_postgres_files() or check_fixtures()
        return code
    if args.command == 'postgres-up':
        return postgres_up()
    if args.command == 'write-native-env':
        write_env_file(args.runtime_dir / 'native-host.env', native_host_env(args.runtime_dir))
        fixture = find_ncguard_fixture()
        if fixture:
            write_env_file(args.runtime_dir / 'ncguard-host.env', ncguard_host_env(args.runtime_dir, fixture))
            _msg(str(fixture))
        return 0
    if args.command == 'write-ncguard-env':
        fixture = find_ncguard_fixture()
        if not fixture:
            _msg('[WARNING] NCGuard fixture not found; the NCGuard window will not be started.')
            return 2
        write_env_file(args.runtime_dir / 'ncguard-host.env', ncguard_host_env(args.runtime_dir, fixture))
        _msg(str(fixture))
        return 0
    if args.command == 'wait-ports':
        return wait_ports(args.ports, args.timeout)
    if args.command == 'write-session':
        write_session(ncguard=args.ncguard)
        return 0
    if args.command == 'prepare-launch':
        has_nc = write_launch_scripts(RUNTIME)
        write_session(ncguard=has_nc)
        _msg(str(RUNTIME))
        return 0
    if args.command == 'launch-ncguard':
        return launch_ncguard(args.runtime_dir)
    if args.command == 'stop-servers':
        stop_listeners(load_session())
        try:
            import postgres_dev
            if (HOME / 'data' / 'PG_VERSION').exists():
                postgres_dev.run('pg_ctl', ['stop', '-D', HOME / 'data', '-m', 'fast', '-w'], check=False)
        except Exception:
            pass
        if SESSION.exists():
            SESSION.unlink()
        _msg('A2Core services stopped (dev PostgreSQL too, if the script started it).')
        return 0
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
