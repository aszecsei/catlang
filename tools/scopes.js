// Prints how VS Code's own engine divides files with the grammar in editors/vscode, for check_highlighting.py.
// Usage: node scopes.js <the folder resources/app of VS Code>. The input is a JSON list of source texts.
const fs = require("fs");
const path = require("path");

async function main(app) {
  const engine = (name) => [path.join(app, "node_modules", name), path.join(app, "node_modules.asar", name)]
    .find((folder) => fs.existsSync(folder));
  const { Registry, INITIAL, parseRawGrammar } = require(engine("vscode-textmate"));
  const onig = require(engine("vscode-oniguruma"));
  const wasm = ["node_modules.asar.unpacked", "node_modules"]
    .map((folder) => path.join(app, folder, "vscode-oniguruma/release/onig.wasm")).find((file) => fs.existsSync(file));
  await onig.loadWASM(fs.readFileSync(wasm));

  const file = path.join(__dirname, "../editors/vscode/syntaxes/catlang.tmLanguage.json");
  const registry = new Registry({
    onigLib: Promise.resolve({
      createOnigScanner: (patterns) => new onig.OnigScanner(patterns),
      createOnigString: (text) => new onig.OnigString(text),
    }),
    loadGrammar: async () => parseRawGrammar(fs.readFileSync(file, "utf8"), file),
  });
  const grammar = await registry.loadGrammar("source.catlang");

  // For each text, [start, end, scopes] of every part, with positions in the text.
  const results = JSON.parse(fs.readFileSync(0, "utf8")).map((text) => {
    let state = INITIAL, start = 0;
    const parts = [];
    for (const line of text.split("\n")) {
      const result = grammar.tokenizeLine(line, state);
      for (const t of result.tokens)
        parts.push([start + t.startIndex, start + Math.min(t.endIndex, line.length), t.scopes.slice(1).join(" ")]);
      state = result.ruleStack;
      start += line.length + 1;
    }
    return parts;
  });
  process.stdout.write(JSON.stringify(results));
}

main(process.argv[2]).catch((error) => { console.error(error); process.exit(1); });
