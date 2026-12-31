# catc

The command line of the new compiler. It reads the arguments and the files, and writes the messages. Everything that knows CatLang is in the packages that it uses.

It is not finished: so far, it only checks the syntax and the names. [compiler/README.md](../../compiler/README.md) describes the compiler in F#, which makes every release.

```text
python tools/dev.py --compiler cat catc parse game.cat                  reports the mistakes in the syntax
python tools/dev.py --compiler cat catc parse game.cat --dump syntax    also prints the tree
python tools/dev.py --compiler cat catc parse docs/spec.md              does the same for the code blocks of a document
python tools/dev.py --compiler cat catc check game.cat                  reports the mistakes in the names of a program, too
python tools/dev.py --compiler cat catc check game.cat --dump names     also prints what each name means
python tools/dev.py --compiler cat test                                 runs the suites that this compiler has to pass
```

`--dump outline` prints what other declarations can see, and `--dump text` the text of the tree. The last one is always the text of the file, which `test_syntax.py` checks.

`check` has all options of the compiler in F#. It finds `std`, `math`, and the file `core/core.cat` next to itself, where `tools/dev.py` puts them. `--dump all-names` also prints the names in these libraries, and `--dump resolved` the tree of each declaration with ids instead of names.
