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
preview = sys.argv[1:] == ["--preview"]
if sys.argv[1:] != ["--standalone"]:
    for name in ("ModdingTools/ModdingTools.dll", "ModdingTools/Newtonsoft.Json.dll",
                 "AdaptiveLLMContext/AdaptiveLLMContext.dll", "NovelAIEndpoint.dll"):
        shutil.copy2(game / "BepInEx/plugins" / name, plugins)
shutil.copy2(tests.parent / "bin/Release/netstandard2.1/LocalLLMEndpoint.dll", plugins)
assert list(plugins.glob("LocalLLMEndpoint*.dll")) == [plugins / "LocalLLMEndpoint.dll"]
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
        try:
            self.wfile.write(body)
        except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
            # Changing a draft or closing setup cancels its in-flight discovery.
            if self.command != "GET": raise

    def authorized(self):
        p = self.server.provider
        # Strata's app controls use loopback, its public inference API uses the key.
        key = f"Bearer fixture-{p}" if p >= 3 and not (p == 3 and self.path.startswith("/api/native")) else None
        if p == 4 and getattr(self.server, "rotated", False):
            key = "Bearer rotated-4"
        if self.headers.get("Authorization") != key:
            self.reply({"detail": "Wrong API key"}, 401)
            return False
        return True

    def desktop(self):
        s = self.server
        instances = [{"id": "unrelated", "model": "busy", "status": "loading"}]
        if s.loaded:
            instances.append({"model": "test-model", "id": "native-123", "apiModelId": "public-chat-id",
                              "context": 32768, "status": "ready"})
        return {"installed": {"models": [{"model": "test-model", "ready": True},
                                         {"model": "missing-files", "ready": False}]},
                "instances": instances, "jobs": [{"id": "load-job", "state": "done", "result": {"instanceId": "native-123"}}]}

    def do_GET(self):
        if not self.authorized(): return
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
        elif p == 3 and self.path == "/api/native":
            self.reply(self.desktop())
        elif p == 3 and self.path == "/v1/models":
            self.reply({"data": [{"id": "public-chat-id", "context_length": 32768}] if self.server.loaded else []})
        elif p == 4 and self.path == "/v1/models":
            s = self.server
            self.reply({"data": [
                {"id": "test-model:IQ4_XS", "owned_by": "unsloth-studio", "loaded": s.loaded, "quant": "IQ4_XS",
                 "context_length": s.context, "capabilities": {"vision": True}},
                {"id": "connected/cloud", "owned_by": "external"}, {"id": "vision-gen", "task": "image", "loaded": False},
                {"id": "alias", "alias_for": name, "loaded": s.loaded}]})
        elif p == 5 and self.path == "/v1/status":
            self.reply({"service": "strata", "model": name, "context": {"native": 32768}, "loaded": self.server.loaded})
        else:
            self.reply({}, 404)

    def approval_stream(self, req, question):
        s = self.server
        assert self.headers.get("X-Unsloth-Events") == "1"
        assert req["permission_mode"] == "ask" and req["confirm_tool_calls"] is True
        assert "bypass_permissions" not in req and len(req["session_id"]) == 32
        assert req["session_id"] not in s.sessions
        s.sessions.add(req["session_id"])
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()

        def frame(data):
            self.wfile.write(("data: " + json.dumps(data) + "\r\n\r\n").encode())
            self.wfile.flush()

        if question == "Prepend test":
            frame({"choices": [{"delta": {"content": "Let me check."}}]})
            for i, (tool, args, decision) in enumerate([
                ("web_search", {"query": "Silverpine weather <today> & tomorrow"}, "allow"),
                ("web_search", {"url": "https://example.invalid/weather?a=1&b=2"}, "deny"),
                ("web_search", {"query": "Next question"}, "deny"),
                ("web_search", {"query": "Extra arguments", "image_queries": ["unshown"]}, "deny"),
                ("terminal", {"query": "Unexpected tool"}, "deny"),
            ]):
                approval_id = f"pending-{i}"
                s.waiting = threading.Event()
                s.decision = {"session_id": req["session_id"], "approval_id": approval_id, "decision": decision}
                frame({"type": "tool_start", "tool_name": tool, "arguments": args,
                       "approval_id": approval_id, "awaiting_confirmation": True})
                assert s.waiting.wait(25), "confirmation missing"
                frame({"type": "tool_end", "tool_name": tool, "result": "synthetic result"})
        chunks = ("*looks up*\r", "\n\n", '"Good morning."', "\nEve: extra turn") if question == "Prepend test" else ("veri", "fied\nEve: extra turn")
        for piece in chunks:
            frame({"choices": [{"delta": {"content": piece}}]})
        self.wfile.write(b"data: [DONE]\n\n")

    def do_POST(self):
        if not self.authorized(): return
        req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        p = self.server.provider
        try:
            s = self.server
            if p == 4:
                with (root / "unsloth-requests.jsonl").open("a", encoding="utf-8") as stream:
                    stream.write(json.dumps([self.path, req]) + "\n")
                if self.path == "/api/inference/tool-confirm":
                    assert req == s.decision and not s.waiting.is_set()
                    self.reply({"resolved": True})
                    s.waiting.set()
                    return
            if self.path in ("/api/native/operations", "/api/inference/load", "/v1/load"):
                assert not s.loaded and not servers[p - 1].loaded
                if p == 3:
                    assert self.path == "/api/native/operations"
                    assert req == {"kind": "load", "args": {"model": "test-model", "multiple": True}}
                    s.loaded = True
                    self.reply({"id": "load-job", "state": "running"}, 202)
                elif p == 4:
                    assert self.path == "/api/inference/load"
                    expected = 16384 if s.calls else 8192
                    assert req == {"model_path": "test-model", "gguf_variant": "IQ4_XS", "max_seq_length": expected,
                                   "require_idle": True, "use_saved_settings": True}
                    s.loaded, s.context = True, expected
                    self.reply({"status": "loaded", "model": "test-model", "context_length": expected})
                else:
                    assert p == 5 and self.path == "/v1/load" and req == {"model": "test-model"}
                    s.loaded = True
                    self.reply({"loaded": True})
                return
            if self.path in ("/api/native/instances/native-123/unload", "/api/inference/unload", "/v1/unload"):
                assert s.loaded
                if p == 3: assert self.path.endswith("/native-123/unload") and req == {}
                if p == 4: assert self.path == "/api/inference/unload" and req == {"model_path": "test-model:IQ4_XS"}
                if p == 5: assert self.path == "/v1/unload" and req == {"model": "test-model"}
                s.loaded = False
                s.unloads += 1
                self.reply(self.desktop() if p == 3 else {"status": "unloaded", "loaded": False})
                return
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
            question = req["messages"][-1]["content"]
            ask = p == 4 and question in ("Prepend test", "No system")
            assert req["stream"] is ask
            if not ask:
                assert not {"session_id", "permission_mode", "confirm_tool_calls"}.intersection(req)
                assert not self.headers.get("X-Unsloth-Events")
            if p != 4:
                assert not {"enable_tools", "enabled_tools", "tool_choice", "mcp_enabled"}.intersection(req)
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
                if p >= 3:
                    assert s.loaded and not servers[p - 1].loaded and "max_context_length" not in req
                    assert req["model"] == {3: "public-chat-id", 4: "test-model:IQ4_XS", 5: "test-model"}[p]
                    if p == 4:
                        search = question in ("Prepend test", "No system", "Search only")
                        assert req["enable_thinking"] is False and req["mcp_enabled"] is False
                        assert req["enable_tools"] is search and req["enabled_tools"] == (["web_search"] if search else [])
                        assert req.get("tool_choice") == (None if search else "none")
                        if search: assert "stop" not in req
                        assert "reasoning_effort" not in req
                    else:
                        assert req["reasoning_effort"] == "none" and req["strata_mcp"] is False
                        assert "enable_thinking" not in req
                opts = req
            extra = 'Be concise.\nKeep "quotes" & <tags>.'
            systems = [m["content"] for m in req["messages"] if m["role"] == "system"]
            paragraphs = {
                "Split opening": '\r\n*The keeper sets the ledger down and looks up from her desk.*  \r\n \r\n  "What brings you here?"\r\nAlex: wrong turn',
                "Plain speech": "Kay: *turns*\nGood morning.\nPlayer: extra turn",
                "Next speaker": "*waits*\n\nStranger: not part of this reply",
                "Already spoken": "*waves* Hello.\nAnother paragraph.",
                "Single action": "*nods*\n\nAlex: extra turn",
            }
            if question.startswith("Structured"):
                assert systems == ["Story"]
                assert "\n" in opts["stop"]
                assert 'root ::= "7"' in (req.get("grammar") or question)
                text = "7"
            elif question in paragraphs or any(m["content"].startswith("Prefilled action") for m in req["messages"]):
                assert opts["stop"] == ["<user>", "<assistant>", "Player:", "SYSTEM:"]
                text = paragraphs.get(question, "Kay: *nods*\n\n“Come in.”\nAlex: wrong turn")
            elif question == "Command lines":
                assert "\n" in opts["stop"]
                text = "7\nwrong"
            elif question in ("Prepend test", "Append test", "No system", "Search only", "Plain command", "Reset test"):
                assert systems == {
                    "Prepend test": [extra + "\n\nStory"], "Append test": ["Story\n\n" + extra],
                    "No system": [extra], "Search only": ["Story"], "Plain command": [], "Reset test": ["Story"]
                }[question], systems
                if ask:
                    return self.approval_stream(req, question)
                if p == 4 and question == "Reset test":
                    self.server.rotated = True
                text = "verified\nEve: extra turn" if p == 4 and search else "verified"
            elif question == "Say yes":
                assert opts.get("num_predict", opts.get("max_tokens")) == 16
                if p < 2: assert opts.get("num_ctx", opts.get("max_context_length")) == expected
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
                assert question.endswith("Kay: *") and "\n" not in opts["stop"]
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
env.pop("SILVERPINE_PROBE_DISCOVERY", None)
env.pop("SILVERPINE_PROBE_AUTH", None)
if len(sys.argv) == 5 and sys.argv[1] in ("--live", "--discover", "--auth"):
    provider = ["kobold", "ollama", "studio", "strata", "unsloth", "terminal"].index(sys.argv[2])
    port, model = sys.argv[3:]
    ports = [""] * 6
    ports[provider] = port
    if sys.argv[1] == "--discover": env["SILVERPINE_PROBE_DISCOVERY"] = "1"
    if sys.argv[1] == "--auth": env["SILVERPINE_PROBE_AUTH"] = "1"
    env.update(SILVERPINE_PROBE_PORTS=",".join(ports), SILVERPINE_PROBE_MODEL=model)
elif len(sys.argv) == 1 or saved or preview:
    for provider in range(6):
        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        server.provider, server.calls = provider, []
        server.loaded, server.unloads = provider == (2 if saved else 0), 0
        if provider == 2 and saved:
            server.instance, server.context = "preloaded", 32768
        server.catalogs, server.refused, server.evicted = 0, False, False
        if provider == 4:
            server.context = None
            server.sessions = set()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        servers.append(server)
    env["SILVERPINE_PROBE_PORTS"] = ",".join(str(s.server_port) for s in servers)
else:
    sys.exit("Usage: run_probe.py [--preview | --standalone | --conflict | --live/--discover/--auth kobold|ollama|studio|strata|unsloth|terminal PORT MODEL]")
env.pop("SILVERPINE_PROBE_SAVED", None)
if servers:
    env.pop("SILVERPINE_PROBE_MODEL", None)
    (bep / "config").mkdir()
    config = "".join(f"[{name}]\nPort = {s.server_port}\n" for name, s in zip(("KoboldCpp", "Ollama", "LM Studio"), servers))
    if not saved:
        config += f"[Strata]\nPort = {servers[3].server_port}\n[Unsloth Studio]\nPort = {servers[4].server_port}\n"
        (bep / "config/saelac.silverpine.localllmendpoint.dialogue.json").write_text(json.dumps([
            {"service":"Unsloth", "model":"legacy-enabled", "WebSearch":True, "placement":"Disabled", "Prompt":""}
        ]))
    if saved:
        env["SILVERPINE_PROBE_SAVED"] = "1"
        config += "Model = missing-model\n[Endpoint]\nService = LMStudio\nSelected = true\n"
    if sys.argv[1:] == ["--conflict"]:
        (bep / "config/com.silverpine.novelai-endpoint.cfg").write_text("[Endpoint]\nUse NovelAI = true\n")
    (bep / "config/saelac.silverpine.localllmendpoint.cfg").write_text(config)
args = [str(game / "Silverpine.exe"), "-batchmode", "-nographics", "-logFile", str(root / "player.log"),
        "--doorstop-target-assembly", str(bep / "core/BepInEx.Preloader.dll")]
if preview:
    env["SILVERPINE_PROBE_PREVIEW"] = "1"
    args.remove("-nographics")
else:
    env.pop("SILVERPINE_PROBE_PREVIEW", None)
def launch(player):
    subprocess.run(args, cwd=player, env=env, timeout=360, creationflags=subprocess.CREATE_NO_WINDOW)


if (preview or saved) and os.environ.get("SILVERPINE_PROBE_PRIVATE_PLAYER") == "1":
    # A separate Unity player for UI and startup checks while the main game is in use.
    # Exclude saves, keys, the real plugin directory and bundled model weights.
    with tempfile.TemporaryDirectory(dir=root) as scratch:
        player = Path(scratch)
        for name in ("UnityPlayer.dll", "winhttp.dll", "doorstop_config.ini"):
            shutil.copy2(game / name, player)
        shutil.copytree(game / "MonoBleedingEdge", player / "MonoBleedingEdge")
        data = player / "LocalLLMPreview_Data"
        shutil.copytree(game / "Silverpine_Data", data, ignore=shutil.ignore_patterns("StreamingAssets"))
        (data / "StreamingAssets").mkdir()
        (data / "app.info").write_text("SilverpineTests\nLocalLLMPreview\n")
        args[0] = str(shutil.copy2(game / "Silverpine.exe", player / "LocalLLMPreview.exe"))
        launch(player)
else:
    launch(game)
print(result.read_text() if result.exists() else "Missing probe result", flush=True)
assert result.exists() and result.read_text().startswith("PASS")
assert "TMP_InputField.GenerateHightlight" not in (root / "player.log").read_text(errors="replace")
if saved:
    assert servers[2].unloads == 1 and not servers[2].loaded
    assert all(not s.loaded for s in servers)
elif servers:
    assert all(s.calls == [8192, 16384] for s in servers)
    assert all(not s.loaded and s.unloads == (2 if s.provider in (2, 4) else 1) for s in servers)
    assert servers[2].evicted
    assert len(servers[4].sessions) == 2
if not servers and sys.argv[1] == "--live":
    url = f"http://127.0.0.1:{port}/"
    path = ["api/extra/true_max_context_length", "api/ps", "api/v1/models", "v1/models", "v1/models", "v1/status"][provider]
    body = json.loads(Path(str(result) + ".host.json").read_text())
    if provider == 0:
        capacity = body["value"]
    elif provider == 1:
        capacity = next(m["context_length"] for m in body["models"] if m["name"] == model)
    elif provider == 2:
        instances = next(m["loaded_instances"] for m in body["models"] if m["key"] == model)
        capacity = max(i["config"]["context_length"] for i in instances)
    elif provider == 5:
        capacity = body["context"]["native"]
    else:
        capacity = next(m["context_length"] for m in body["data"] if m["id"] == model)
    print("Host-reported context:", capacity, flush=True)
    assert capacity >= 16384
    state_path = "api/extra/version" if provider == 0 else path
    with urllib.request.urlopen(url + state_path, timeout=10) as response:
        state = json.load(response)
    if provider == 0: assert state["llm"] is False
    elif provider == 1: assert all(m["name"] != model for m in state["models"])
    elif provider == 2: assert not next(m["loaded_instances"] for m in state["models"] if m["key"] == model)
    elif provider == 5: assert state["loaded"] is False
    else: assert not any(m["id"] == model and m.get("loaded", True) for m in state["data"])
    print("Model unload confirmed by host.", flush=True)
