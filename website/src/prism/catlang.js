// The colors of CatLang code. The words are the same as in editors/vscode/syntaxes/catlang.tmLanguage.json.

const ESCAPE = /\\(?:u\{[0-9A-Fa-f]+\}|[nt"'\\])/;

export default function addCatLang(Prism) {
  const nestedComment = (depth) =>
    depth === 0 ? '[^]' : `/\\*(?:(?!/\\*|\\*/)[^]|${nestedComment(depth - 1)})*\\*/`;

  // A hole can contain a string or a struct value, as in f"{names["Tom"]}".
  const string = String.raw`"(?:\\.|[^"\\\n])*"`;
  const hole = (depth) =>
    String.raw`\{(?:${string}|[^{}"\n]${depth === 0 ? '' : `|${hole(depth - 1)}`})*\}`;

  Prism.languages.catlang = {
    comment: [
      {pattern: new RegExp(nestedComment(3)), greedy: true},
      {pattern: /\/\/.*/, greedy: true},
    ],
    'formatted-string': {
      pattern: new RegExp(String.raw`\bf"(?:\\.|\{\{|\}\}|${hole(2)}|[^"\\\n{}])*"`),
      greedy: true,
      inside: {
        escape: {pattern: new RegExp(`(^|[^\\\\])(?:${ESCAPE.source}|\\{\\{|\\}\\})`), lookbehind: true, alias: 'constant'},
        interpolation: {
          pattern: new RegExp(hole(2)),
          inside: {
            format: {pattern: /:[^:{}"\n]*(?=\}$)/, alias: 'constant'},
            punctuation: /^\{|\}$/,
            expression: {pattern: /[^]+/, inside: null},
          },
        },
        string: /[^]+/,
      },
    },
    string: {pattern: /\b[cw]?"(?:\\.|[^"\\\n])*"|"(?:\\.|[^"\\\n])*"/, greedy: true, inside: {constant: ESCAPE}},
    char: {pattern: /'(?:\\u\{[0-9A-Fa-f]+\}|\\[nt"'\\]|[^\\'\n])'/u, greedy: true, alias: 'string'},
    annotation: {pattern: /@\s*[a-z_]\w*/, alias: 'attr-name'},
    'function-definition': {pattern: /(\bfn\s+)[\p{L}_]\w*/u, lookbehind: true, alias: 'function'},
    keyword: [
      // `thread` is a name everywhere else. This comes first, because it needs the words around it.
      {pattern: /(\bglobal\s+)thread(?=\s+var\b)/, lookbehind: true},
      /\b(?:as|break|case|const|continue|defer|dyn|else|embed|enum|errdefer|export|extern|fn|for|global|if|implement|import|in|interface|let|match|module|owned|params|private|return|self|struct|type|unchecked|uninit|union|var|via|while)\b/,
      /\bdefault(?=\s*=>)/,
      // `bits` and `at` are names everywhere else.
      /\bbits(?=\s+[\p{L}_]\w*\s*:)/u,
      {pattern: /([\w>)\]] )at(?=\s+(?!(?:as|if|else|in|via)\b)\w)/, lookbehind: true},
    ],
    boolean: /\b(?:true|false)\b/,
    builtin: /\b(?:[iu](?:8|16|32|64|size)|f32|f64|bool|char|string|Never|Self)\b/,
    constant: /\b[A-Z][A-Z0-9_]+\b/,
    'class-name': /\b[A-Z]\w*/,
    function: /\b[\p{Ll}_]\w*(?=\()/u,
    number: /\b(?:0x[0-9A-Fa-f_]+|0b[01_]+|[0-9][0-9_]*(?:\.[0-9][0-9_]*(?:[eE][+-]?[0-9][0-9_]*)?)?)\b/,
    operator: /=>|->|\.\.=?|[-+*/%&|^<>=!~?]+/,
    punctuation: /[.,:;()[\]{}]/,
  };

  Prism.languages.catlang['formatted-string'].inside.interpolation.inside.expression.inside = Prism.languages.catlang;
}
