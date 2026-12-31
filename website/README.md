# The CatLang Website

This folder turns the documents in [`docs/`](../docs) into <https://aszecsei.github.io/catlang/>, with [Docusaurus](https://docusaurus.io). To change a text, edit it in `docs/`. The site needs [Node.js](https://nodejs.org) 22 or newer:

```text
npm ci
npm start            shows the site, and updates it while you edit
npm run build        builds it in the folder build, and reports broken links
npm test             checks how CatLang code is colored
```

A new document also needs a line in `sidebars.js`, except for an RFC, which only needs one in the table of `docs/rfcs/index.md`. The documents stay plain Markdown, so that GitHub shows them too: links go to `.md` files, and a code block without a language contains CatLang. If its output follows in a `text` block, `python tools/check_docs.py` runs the program and compares them.

`src/prism/catlang.js` colors CatLang code. A new keyword has to be added there and in the extension for VS Code.

A push to `main` that changes the documents publishes the site: the workflow `.github/workflows/docs.yml` commits the result to the branch `gh-pages`. Pull requests only build it.
