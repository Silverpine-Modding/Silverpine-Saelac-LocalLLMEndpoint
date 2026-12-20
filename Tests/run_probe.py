"""Run after building the plugin and RuntimeProbe in Release on Windows."""
import json
import os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.request

tests = Path(__file__).resolve().parent
game = tests.parents[2]
root = Path(tempfile.mkdtemp(prefix="runtime-", dir=tests / "obj"))
bep = root / "BepInEx"
print("Isolated runtime logs:", root, flush=True)
shutil.copytree(game / "BepInEx/core", bep / "core")
plugins = bep / "plugins"
plugins.mkdir()
saved = sys.argv[1:] in (["--standalone"], ["--conflict"])
if sys.argv[1:] != ["--standalone"]:
    for name in ("ModdingTools/ModdingTools.dll", "ModdingTools/Newtonsoft.Json.dll",
                 "AdaptiveLLMContext/AdaptiveLLMContext.dll", "NovelAIEndpoint.dll"):
        shutil.copy2(game / "BepInEx/plugins" / name, plugins)
shutil.copy2(tests.parent / "bin/Release/netstandard2.1/LocalLLMEndpoint.dll", plugins)
shutil.copy2(tests / "bin/Release/netstandard2.1/RuntimeProbe.dll", plugins)


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply(self, value, status=200):
        body = json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        name = "test-model"
        p = self.server.provider
        if p == 0 and self.path == "/v1/models":
            self.reply({"data": [{"id": name}, {"id": name}]})
        elif p == 0 and self.path == "/api/extra/version":
            self.reply({"llm": self.server.loaded})
        elif p == 1 and self.path == "/api/ps":
            self.reply({"models": [{"name": name}] if self.server.loaded else []})
        elif p == 1 and self.path == "/api/tags":
            self.reply({"models": [{"name": name}, {"name": "embed-only", "capabilities": ["embedding"]}]})
        elif p == 2 and self.path == "/api/v1/models":
            self.server.catalogs += 1
            instances = []
            if self.server.loaded:
                instances.append({"id": self.server.instance, "config": {"context_length": self.server.context}})
            self.reply({"models": [{"type": "embedding", "key": "embed"},
                                   {"type": "llm", "key": name, "max_context_length": 32768, "loaded_instances": instances}]})
        else:
            self.reply({}, 404)

    def do_POST(self):
        req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        p = self.server.provider
        try:
            assert "Authorization" not in self.headers
            if p == 1 and self.path == "/api/show":
                assert req == {"model": "test-model"}
                if not self.server.refused:
                    self.server.refused = True
                    self.reply({"error": "model not found"}, 404)
                else:
                    self.reply({"capabilities": ["completion"]})
                return
            if self.path in ("/api/admin/reload_config", "/api/generate", "/api/v1/models/unload"):
                assert self.path == ("/api/admin/reload_config", "/api/generate", "/api/v1/models/unload")[p]
                if p == 0:
                    assert req == {"filename": "unload_model"}
                    if not self.server.refused:
                        self.server.refused = True
                        self.reply({"success": False})
                        return
                    time.sleep(0.15)
                if p == 1: assert req == {"model": "test-model", "keep_alive": 0, "stream": False}
                if p == 2: assert req == {"instance_id": self.server.instance}
                self.server.loaded = False
                self.server.unloads += 1
                self.reply({"success": True})
                return
            expected = 8192 if not self.server.calls else 16384
            if self.path == "/api/v1/models/load" and p == 2:
                assert not self.server.loaded and req["model"] == "test-model" and req["context_length"] == expected
                self.server.instance = f"instance-{expected}-{self.server.evicted}"
                self.server.context, self.server.loaded = expected, True
                self.reply({"instance_id": self.server.instance, "load_config": {"context_length": expected}})
                return
            assert req["stream"] is False
            question = req["messages"][-1]["content"]
            if p == 1:
                assert self.path == "/api/chat" and req["model"] == "test-model"
                assert not servers[0].loaded
                opts = req["options"]
            else:
                assert self.path == "/v1/chat/completions"
                if p == 0: assert req["model"] == "test-model"
                if p == 2:
                    assert not servers[1].loaded
                    assert req["model"] == self.server.instance and "max_context_length" not in req
                opts = req
            if question == "Say yes":
                assert opts.get("num_predict", opts.get("max_tokens")) == 16
                if p != 2: assert opts.get("num_ctx", opts.get("max_context_length")) == expected
                self.server.calls.append(expected)
                self.server.baseline = self.server.catalogs
                text = "yes"
            elif question == "Still active":
                assert p == 0
                text = "old"
            elif question == "During switch":
                assert p == 1
                text = "new"
            elif question == "Cache hit":
                assert p == 2 and self.server.catalogs == self.server.baseline
                text = "cached"
            elif question == "Recovered selection":
                assert p == 2 and self.server.instance == "preloaded"
                text = "ready"
            elif question == "After eviction":
                assert p == 2
                if not self.server.evicted:
                    self.server.evicted, self.server.loaded = True, False
                    self.reply({"error": {"message": "Instance not found"}}, 404)
                    return
                assert self.server.loaded
                text = "recovered"
            else:
                assert question.endswith("Kay: *") and "\n" in opts["stop"]
                assert req["messages"][0] == {"role": "system", "content": "Story"}
                assert req["messages"][-1]["role"] == ("assistant" if p == 0 else "user")
                text = "\nKay: *waves*Alex: extra turn"
            self.server.loaded = True
            choice = {"message": {"role": "assistant", "content": text}}
            self.reply(choice if p == 1 else {"choices": [choice]})
        except (AssertionError, KeyError, IndexError) as ex:
            print("Unexpected request", p, self.path, req, repr(ex), flush=True)
            self.reply({"error": {"message": "Invalid fixture request"}}, 400)


result = root / "result.txt"
env = dict(os.environ, SILVERPINE_PROBE_RESULT=str(result))
servers = []
if len(sys.argv) == 5 and sys.argv[1] == "--live":
    provider = ["kobold", "ollama", "studio"].index(sys.argv[2])
    port, model = sys.argv[3:]
    ports = ["", "", ""]
    ports[provider] = port
    env.update(SILVERPINE_PROBE_PORTS=",".join(ports), SILVERPINE_PROBE_MODEL=model)
elif len(sys.argv) == 1 or saved:
    for provider in range(3):
        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        server.provider, server.calls = provider, []
        server.loaded, server.unloads = provider == (2 if saved else 0), 0
        if provider == 2 and saved:
            server.instance, server.context = "preloaded", 32768
        server.catalogs, server.refused, server.evicted = 0, False, False
        threading.Thread(target=server.serve_forever, daemon=True).start()
        servers.append(server)
    env["SILVERPINE_PROBE_PORTS"] = ",".join(str(s.server_port) for s in servers)
else:
    sys.exit("Usage: run_probe.py [--standalone | --conflict | --live kobold|ollama|studio PORT MODEL]")
env.pop("SILVERPINE_PROBE_SAVED", None)
if servers:
    env.pop("SILVERPINE_PROBE_MODEL", None)
    (bep / "config").mkdir()
    config = "".join(f"[{name}]\nPort = {s.server_port}\n" for name, s in zip(("KoboldCpp", "Ollama", "LM Studio"), servers))
    if saved:
        env["SILVERPINE_PROBE_SAVED"] = "1"
        config += "Model = missing-model\n[Endpoint]\nService = LMStudio\nSelected = true\n"
    if sys.argv[1:] == ["--conflict"]:
        (bep / "config/com.silverpine.novelai-endpoint.cfg").write_text("[Endpoint]\nUse NovelAI = true\n")
    (bep / "config/saelac.silverpine.localllmendpoint.cfg").write_text(config)
args = [str(game / "Silverpine.exe"), "-batchmode", "-nographics", "-logFile", str(root / "player.log"),
        "--doorstop-target-assembly", str(bep / "core/BepInEx.Preloader.dll")]
subprocess.run(args, cwd=game, env=env, timeout=360, creationflags=subprocess.CREATE_NO_WINDOW)
print(result.read_text() if result.exists() else "Missing probe result", flush=True)
assert result.exists() and result.read_text().startswith("PASS")
if saved:
    assert servers[2].unloads == 1 and not servers[2].loaded
    assert all(not s.loaded for s in servers)
elif servers:
    assert all(s.calls == [8192, 16384] for s in servers)
    assert all(not s.loaded and s.unloads == (2 if s.provider == 2 else 1) for s in servers)
    assert servers[2].evicted
if not servers:
    url = f"http://127.0.0.1:{port}/"
    path = ["api/extra/true_max_context_length", "api/ps", "api/v1/models"][provider]
    body = json.loads(Path(str(result) + ".host.json").read_text())
    if provider == 0:
        capacity = body["value"]
    elif provider == 1:
        capacity = next(m["context_length"] for m in body["models"] if m["name"] == model)
    else:
        instances = next(m["loaded_instances"] for m in body["models"] if m["key"] == model)
        capacity = max(i["config"]["context_length"] for i in instances)
    print("Host-reported context:", capacity, flush=True)
    assert capacity >= 16384
    state_path = "api/extra/version" if provider == 0 else path
    with urllib.request.urlopen(url + state_path, timeout=10) as response:
        state = json.load(response)
    if provider == 0: assert state["llm"] is False
    elif provider == 1: assert all(m["name"] != model for m in state["models"])
    else: assert not next(m["loaded_instances"] for m in state["models"] if m["key"] == model)
    print("Model unload confirmed by host.", flush=True)
