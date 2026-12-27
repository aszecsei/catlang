"""A small client for `catc lsp`, for test_lsp.py."""
import json
import subprocess
import tempfile
import threading
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CATC = ROOT / "compiler/bin/Release/net10.0/catc.dll"
# The same compiler, with `purr` next to it.
CATC_WITH_PURR = ROOT / "purr/bin/Release/net10.0/catc.dll"


class Client:
    """Starts the server. Positions are pairs of a line and a character, which start at 0."""

    # An answer that takes longer is a failure. A long search takes under 10 seconds, but much longer on a small, busy computer.
    SECONDS = 120

    def __init__(self, folder, *options, compiler=CATC, environment=None):
        # The server would wait if nobody read its log from a pipe.
        self.log = tempfile.TemporaryFile()
        self.process = subprocess.Popen(["dotnet", str(compiler), "lsp", *options], stdin=subprocess.PIPE,
                                        stdout=subprocess.PIPE, stderr=self.log, env=environment)
        self.count, self.versions, self.diagnostics, self.messages, self.progress = 0, {}, {}, [], []
        self.legend = self.request("initialize", {
            "processId": None, "rootUri": folder.as_uri(),
            "capabilities": {"window": {"workDoneProgress": True}, "textDocument": {"completion": {"completionItem": {"snippetSupport": True}}}},
            "initializationOptions": {"hintCommand": "show.hint"},
            "workspaceFolders": [{"uri": folder.as_uri(), "name": folder.name}],
        })["capabilities"]["semanticTokensProvider"]["legend"]
        self.notify("initialized", {})

    def send(self, message):
        body = json.dumps({"jsonrpc": "2.0", **message}).encode()
        self.process.stdin.write(b"Content-Length: %d\r\n\r\n" % len(body) + body)
        self.process.stdin.flush()

    def read(self):
        length = 0
        while line := self.process.stdout.readline().strip():
            length = int(line.split(b":")[1])
        if not length:
            self.process.wait(10)
            raise EOFError(f"the server ended: {self.read_log()[-3000:]}")
        message = json.loads(self.process.stdout.read(length))
        if message.get("method") == "textDocument/publishDiagnostics":
            self.diagnostics[message["params"]["uri"]] = message["params"]["diagnostics"]
        if message.get("method") == "window/showMessage":
            self.messages.append(message["params"]["message"])
        if message.get("method") == "$/progress":
            self.progress.append(message["params"])
        return message

    def read_log(self):
        self.log.seek(0)
        return self.log.read().decode("utf-8", "replace")

    def notify(self, method, params):
        self.send({"method": method, "params": params})

    def request(self, method, params):
        self.count += 1
        self.send({"id": self.count, "method": method, "params": params})
        limit = threading.Timer(self.SECONDS, self.process.kill)
        limit.start()
        try:
            while (message := self.read()).get("id") != self.count:
                pass
        finally:
            limit.cancel()
        if "error" in message:
            raise RuntimeError(message["error"]["message"])
        return message["result"]

    def open(self, path, text=None):
        text = path.read_text(encoding="utf-8") if text is None else text
        self.versions[path] = 1
        self.notify("textDocument/didOpen", {"textDocument": {
            "uri": path.as_uri(), "languageId": "catlang", "version": 1, "text": text}})

    def change(self, path, text):
        self.versions[path] += 1
        self.notify("textDocument/didChange", {
            "textDocument": {"uri": path.as_uri(), "version": self.versions[path]}, "contentChanges": [{"text": text}]})

    def close(self, path):
        self.notify("textDocument/didClose", {"textDocument": {"uri": path.as_uri()}})

    def about(self, method, path, at=None):
        params = {"textDocument": {"uri": path.as_uri()}}
        if at:
            params["position"] = {"line": at[0], "character": at[1]}
        return self.request(f"textDocument/{method}", params)

    def hover(self, path, at):
        found = self.about("hover", path, at)
        return found and found["contents"]["value"]

    def begin(self, method, params):
        """Sends a request without waiting for its answer."""
        self.count += 1
        self.send({"id": self.count, "method": method, "params": params})
        return self.count

    def offers(self, path, at):
        """The entries of the completion list by their label, in the order in which an editor shows them."""
        items = self.about("completion", path, at)
        return {item["label"]: item for item in sorted(items, key=lambda item: item["sortText"], reverse=True)[::-1]}

    def mistakes(self, path):
        """What the server reports for a file, after it has looked at the last change."""
        self.about("semanticTokens/full", path)
        return self.diagnostics.get(path.as_uri(), [])

    def tokens(self, path):
        """The type and the modifiers of each colored name, by its position."""
        data, line, character, found = self.about("semanticTokens/full", path)["data"], 0, 0, {}
        for i in range(0, len(data), 5):
            down, right, length, kind, modifiers = data[i:i + 5]
            line, character = line + down, right if down else character + right
            names = [name for bit, name in enumerate(self.legend["tokenModifiers"]) if modifiers >> bit & 1]
            found[line, character] = (length, " ".join([self.legend["tokenTypes"][kind], *names]))
        return found

    def stop(self):
        self.request("shutdown", None)
        self.notify("exit", None)
        code = self.process.wait(10)
        return code, self.read_log()
