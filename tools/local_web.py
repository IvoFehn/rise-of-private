"""Run a local browser test with a private disposable PostgreSQL cluster."""
import argparse
import os
from pathlib import Path
import secrets
import socket
import sys
import subprocess as sp
import shutil
import time
import urllib.request
from contextlib import contextmanager

@contextmanager
def scratch():
    path = Path(os.environ["LOCALAPPDATA"]) / ("local-web-" + secrets.token_hex(12))
    path.mkdir()
    try:
        yield path
    finally:
        shutil.rmtree(path)


ROOT = Path(__file__).resolve().parents[1]


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_ready(server, url):
    for _ in range(150):
        if server.poll() is not None:
            raise RuntimeError("Server exited during startup")
        try:
            with urllib.request.urlopen(url, timeout=1) as response:
                if response.status == 200:
                    return
        except OSError:
            time.sleep(.1)
    raise TimeoutError("Server did not start")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin", required=True, type=Path)
    sibling = ROOT.parent / "rise-of-web"
    if not sibling.exists() and (ROOT.parent / "webport").is_dir():
        sibling = ROOT.parent / "webport"
    parser.add_argument("--web", type=Path, default=sibling)
    parser.add_argument("--test", action="store_true")
    parser.add_argument("--sample-client", type=Path, help="Optional input for the independent one-archive importer check")
    parser.add_argument("--archive", default="scriptable_1112.lb")
    args = parser.parse_args()
    web = args.web.resolve()
    pg = args.pg_bin.resolve()
    dll = ROOT / "src/Rok.ScoutFeature/bin/Release/net8.0/Rok.ScoutFeature.dll"
    if not dll.is_file() or not (web / "local.html").is_file():
        parser.error("Build Release first and provide a sibling rise-of-web checkout")
    if args.sample_client:
        for option in (["--list"], ["--archive", args.archive], ["--archive", args.archive]):
            sp.run([sys.executable, web / "tools/assets.py", args.sample_client.resolve(), *option],
                   check=True, timeout=90)
    with scratch() as folder:
        state = Path(folder) / "runtime"
        state.mkdir()
        data = state / "postgres"
        secret = secrets.token_hex(24)
        pw = state / "initial-password"
        pw.write_text(secret + "\n", encoding="ascii")
        dbport = str(port())
        def run(tool, *params, **kwargs):
            sp.run([pg / tool, *params], cwd=state, check=True, timeout=45, **kwargs)
        run("initdb", "-D", data, "-U", "localadmin", "-A", "scram-sha-256",
            "--pwfile", pw, "--locale=C", "-E", "UTF8")
        pw.unlink()
        run("pg_ctl", "-D", data, "-l", state / "db.log", "-o",
            f"-p {dbport} -h 127.0.0.1", "-w", "start")
        try:
            run("createdb", "-h", "127.0.0.1", "-p", dbport, "-U", "localadmin",
                "rok_web_local", env=dict(os.environ, PGPASSWORD=secret))
            conn = f"Host=127.0.0.1;Port={dbport};Database=rok_web_local;Username=localadmin;Password={secret}"
            password = secrets.token_hex(20)
            for phase in (["first", "restart"] if args.test else ["manual"]):
                http = str(port())
                url = "http://127.0.0.1:" + http
                server = sp.Popen(["dotnet", dll, "--local-web", web, state, http], cwd=ROOT,
                    env=dict(os.environ, ROK_WEB_DATABASE=conn, Logging__LogLevel__Default="Warning"))
                try:
                    wait_ready(server, url)
                    if args.test:
                        sp.run(["node", web / "test/local-browser.cjs", phase], check=True,
                               timeout=45, env=dict(os.environ, LOCAL_URL=url, LOCAL_TEST_PASSWORD=password))
                    else:
                        print("Temporary local city:", url, flush=True)
                        server.wait(timeout=1800)
                finally:
                    if server.poll() is None:
                        server.terminate()
                    server.wait(timeout=8)
        finally:
            run("pg_ctl", "-D", data, "-m", "fast", "-w", "stop")


if __name__ == "__main__":
    main()
