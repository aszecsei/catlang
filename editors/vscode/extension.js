// Starts `catc lsp`, the language server that is a part of the compiler, and connects VS Code to it.
const fs = require("fs");
const os = require("os");
const path = require("path");
const vscode = require("vscode");
const { LanguageClient } = require("vscode-languageclient/node");

let client;
let copy;

/// The compiler in the settings, or the one that was built in the repository that contains this extension, or `catc`.
async function findCompiler(context) {
  const chosen = vscode.workspace.getConfiguration("catlang").get("compiler");
  if (chosen) return chosen;
  const built = context.asAbsolutePath("../../compiler/bin/Release/net10.0/catc.dll");
  if (!fs.existsSync(built)) return "catc";
  // Windows locks the files of a running program, so the compiler could not be built again. The server is a copy.
  copy = fs.mkdtempSync(path.join(os.tmpdir(), "catlang-"));
  await fs.promises.cp(path.dirname(built), copy, { recursive: true });
  return path.join(copy, "catc.dll");
}

async function start(context) {
  const compiler = await findCompiler(context);
  const args = ["lsp", ...vscode.workspace.getConfiguration("catlang").get("arguments")];
  const server = compiler.endsWith(".dll") ? { command: "dotnet", args: [compiler, ...args] } : { command: compiler, args };
  const folder = vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
  const watcher = vscode.workspace.createFileSystemWatcher("**/*.cat");
  const started = new LanguageClient("catlang", "CatLang", { ...server, options: { cwd: folder } }, {
    documentSelector: [{ scheme: "file", language: "catlang" }],
    synchronize: { fileEvents: watcher },
    // After a function name was inserted, the server asks for its parameters with this command.
    initializationOptions: { hintCommand: "editor.action.triggerParameterHints" },
  });
  client = { stop: async () => { watcher.dispose(); await started.dispose(); } };
  try {
    await started.start();
  } catch (error) {
    vscode.window.showErrorMessage(
      `CatLang could not start \`${compiler}\`. Build the compiler, or set \`catlang.compiler\`. ${error.message ?? error}`);
  }
}

async function stop() {
  const [oldClient, oldCopy] = [client, copy];
  client = copy = undefined;
  try {
    await oldClient?.stop();
  } catch {
    // It did not start, or it has ended already.
  }
  if (oldCopy) fs.rmSync(oldCopy, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
}

exports.activate = async (context) => {
  const restart = async () => { await stop(); await start(context); };
  context.subscriptions.push(
    vscode.commands.registerCommand("catlang.restart", restart),
    vscode.workspace.onDidChangeConfiguration((change) => { if (change.affectsConfiguration("catlang")) return restart(); }));
  await start(context);
};

exports.deactivate = stop;
