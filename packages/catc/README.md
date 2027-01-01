# catc

The command line of the new compiler. It reads the arguments and the files, and writes the messages. Everything that knows CatLang is in the packages that it uses.

It knows the whole language, and passes all programs in `tests/`. [compiler/README.md](../../compiler/README.md) describes the compiler in F#, which is still the one that `purr`, the editors, and every release use. The nightly release also has this one, as `catc-next`. It computes everything again each time, and has no language server.

The compiler compiles itself. `--compiler cat` uses the result, as [compiler/README.md](../../compiler/README.md#the-compiler-compiles-itself) explains. `--compiler cat-debug` uses a debug build of it, which also finds mistakes in how the compiler uses memory.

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

The commands and options are those of the compiler in F#, except for `interpret`, the files of `parse`, and `--dump`. All commands for a program go through [`driver`](../driver). `interpret` cannot run tests, call functions of C, or start threads, as the README of [`evaluate`](../evaluate) explains.

The program finds `std`, `math`, and the folder `core` next to itself, where `tools/dev.py` puts them. `--version` prints the file `version.txt` from there.

| `check --dump` | What it prints |
| --- | --- |
| `names`, `all-names` | what each name means, without or with those in the libraries |
| `resolved` | the tree of each declaration with ids instead of names |
| `lowered` | the steps of each function |
| `instances` | the steps of everything that the program needs, with its type arguments |

The first two lines need no types, so they only report the mistakes in names.
