# catc

The command line of the new compiler. It reads the arguments and the files, and writes the messages. Everything that knows CatLang is in the packages that it uses.

It is not finished: so far, it only checks the syntax. [compiler/README.md](../../compiler/README.md) describes the compiler in F#, which makes every release.

```text
python tools/dev.py --compiler cat catc parse game.cat                  reports the mistakes in the syntax
python tools/dev.py --compiler cat catc parse game.cat --dump syntax    also prints the tree
python tools/dev.py --compiler cat catc parse docs/spec.md              does the same for the code blocks of a document
python tools/dev.py --compiler cat test                                 runs the suites that this compiler has to pass
```

`--dump outline` prints what other declarations can see, and `--dump text` the text of the tree. The last one is always the text of the file, which `test_syntax.py` checks.
