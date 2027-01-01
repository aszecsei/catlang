# catc

The command line of the new compiler. It reads the arguments and the files, and writes the messages. Everything that knows CatLang is in the packages that it uses.

It is not finished. It compiles and runs everything in `tests/1-basics` and `tests/2-data`, and much of the other folders. [`check`](../check) has a list of what is missing. In particular, it does not find wrong uses of owned values, and it cannot make a program of tests. [compiler/README.md](../../compiler/README.md) describes the compiler in F#, which makes every release.

```text
python tools/dev.py --compiler cat catc parse game.cat                  reports the mistakes in the syntax
python tools/dev.py --compiler cat catc parse game.cat --dump syntax    also prints the tree
python tools/dev.py --compiler cat catc parse docs/spec.md              does the same for the code blocks of a document
python tools/dev.py --compiler cat catc check game.cat                  reports the mistakes in a program
python tools/dev.py --compiler cat catc check game.cat --dump names     also prints what each name means
python tools/dev.py --compiler cat run game.cat                         compiles a program and runs it
python tools/dev.py --compiler cat catc interpret game.cat              runs it without compiling it
python tools/dev.py --compiler cat test                                 runs the suites that this compiler has to pass
```

`--dump outline` prints what other declarations can see, and `--dump text` the text of the tree. The last one is always the text of the file, which `test_syntax.py` checks.

`check` has all options of the compiler in F#. It finds `std`, `math`, and the file `core/core.cat` next to itself, where `tools/dev.py` puts them.

| `check --dump` | What it prints |
| --- | --- |
| `names`, `all-names` | what each name means, without or with those in the libraries |
| `resolved` | the tree of each declaration with ids instead of names |
| `lowered` | the steps of each function |
| `instances` | the steps of everything that the program needs, with its type arguments |

The first two lines need no types, so they only report the mistakes in names.

`build`, `run`, and `emit-c` have the options of the compiler in F#, too. All commands for a program go through [`driver`](../driver). `interpret` cannot call functions of C or start threads, as the README of [`evaluate`](../evaluate) explains.
