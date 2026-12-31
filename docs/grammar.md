# CatLang Grammar

This document defines the syntax of CatLang exactly. The [specification](spec.md) defines what the syntax means.

## Notation

| Notation | Meaning |
| --- | --- |
| `name = ...` | defines a rule |
| `'x'` | the token `x` |
| `NAME` | a kind of token, described in [Tokens](#tokens) |
| `a b` | `a`, then `b` |
| `a / b` | `a`, or `b` if `a` does not match |
| `a?` `a*` `a+` | optional, zero or more, one or more |
| `&a` `!a` | `a` must follow, or must not follow, but is not consumed |

Choices are ordered: the first alternative that matches is used.

## Tokens

A source file is UTF-8 text. It is divided into tokens from left to right, and each token is as long as possible, with the exceptions below. Spaces, tabs, and comments separate tokens and have no other meaning.

| Token | Form |
| --- | --- |
| `NAME` | a letter or `_`, then letters, digits, and `_`, unless it is a [keyword](spec.md#keywords) |
| `INT` | decimal digits, `0x` and hexadecimal digits, or `0b` and binary digits |
| `FLOAT` | digits, `.`, digits, and an optional exponent such as `e-5` |
| `STRING` | text in double quotes |
| `CSTRING` | a `STRING` with the prefix `c` |
| `WSTRING` | a `STRING` with the prefix `w` |
| `FSTRING` | a `STRING` with the prefix `f`; the text in each pair of braces is an `expr`, optionally followed by `:` and a format |
| `CHAR` | one character or escape sequence in single quotes |
| `NL` | the end of a line, if it ends a statement |

The letters and digits of a `NAME` are those of Unicode, up to the code point U+FFFF. Digits in a number can be separated by `_`, as in `1_000_000`.

There are three exceptions to the rule that a token is as long as possible:

- `>>` and `>>=` are not tokens. They are read as `>` followed by `>` or `>=`, with nothing between them, so that `List<List<i32>>` needs no space.
- After a `.`, digits are always an `INT`, so that `pair.0.1` is two accesses and not a `FLOAT`.
- A number does not include a `.` that is followed by another `.`, so that `0..5` is a range.

`as!` is one token.

### Line Ends

The end of a line is an `NL` token unless one of these is true:

- The innermost open bracket is `(` or `[`.
- The last token on the line cannot end a statement. These are the binary operators except `>`, the assignment operators, and `(` `[` `{` `,` `.` `:` `;` `=>` `->` `as` `as!` `@`.
- The next token cannot begin a statement. These are the binary operators except `+` `-` `*` `&`, the assignment operators, and `.` `,` `:` `)` `]` `=>` `->` `?` `as` `as!` `else` `via`.

`>` is an exception because it can end a type, as in `fn names() -> List<string>`. A comparison with `>` can continue on the next line if that line starts with the `>`.

## Modules

```ebnf
file = seps? (item (seps item)*)? seps?
seps = (NL / ';')+

item = annotation* 'private'? declaration
declaration = import / module / function / struct / enum / bits / type-alias / interface
            / implement / extern / global

annotation = '@' NAME ('(' annotation-arg (',' annotation-arg)* ')')? NL?
annotation-arg = NAME ':' INT / NAME / INT / STRING / 'if' ':' expr

import = 'export'? 'import' path ('.' '{' NL* NAME (comma-or-nl NAME)* comma-or-nl? '}')?
module = 'module' NAME '{' seps? (item (seps item)*)? seps? '}'
path = NAME ('.' NAME)*
comma-or-nl = ',' NL* / NL+
```

## Declarations

```ebnf
function = 'fn' name-or-default type-params? '(' params? ')' ('->' type)? block?
name-or-default = NAME / 'default'
params = param (',' param)* ','?
param = '...' / 'self' (':' type)? / NAME ':' '...' type / NAME ':' 'params'? type ('=' expr)?

type-params = '<' type-param (',' type-param)* ','? '>'
type-param = '...'? NAME requirements?
requirements = ':' type-unary ('+' type-unary)*

struct = 'owned'? 'struct' NAME type-params? fields
fields = '{' NL* (field (comma-or-nl field)* comma-or-nl?)? '}'
field = 'private'? 'embed'? NAME ':' type ('=' expr)?

enum = 'enum' NAME type-params? (':' type)? '{' NL* (variant (comma-or-nl variant)* comma-or-nl?)? '}'
variant = NAME (fields / '(' type (',' type)* ','? ')')? ('=' expr)?

bits = 'bits' NAME ':' type '{' NL* (bits-field (comma-or-nl bits-field)* comma-or-nl?)? '}'
bits-field = 'private'? NAME ':' type 'at' expr

type-alias = 'type' NAME type-params? '=' type

interface = 'interface' NAME type-params? requirements? functions
functions = '{' seps? (member (seps member)*)? seps? '}'
member = annotation* 'private'? function / member-type
member-type = 'type' NAME type-params? requirements? ('=' type)?

implement = 'implement' type-params? type-unary 'for' type-unary (functions / 'via' NAME)?
          / 'implement' type-params? type-unary functions

extern = 'extern' 'union' NAME fields
       / 'extern' STRING (functions / function)

global = 'global' 'thread'? 'var' binding (':' type)? '=' expr
       / 'let' binding (':' type)? '=' expr
```

A function can have no block only in an `interface` or in an `extern` block. `...` as a parameter of its own is allowed only in an `extern` block. A `member-type` has a `type` after `=` in an `implement` block, and only there.

## Types

```ebnf
type = type-unary ('|' type-unary)*
type-unary = ('*' / 'const' / 'dyn' / '?' / '??') type-unary
           / '[' expr? ']' type-unary
           / type-primary
type-primary = function-type
             / '(' (element-type (',' element-type)* ','?)? ')'
             / 'Self' member-name*
             / path type-args? member-name*
member-name = '.' NAME type-args?
element-type = '...'? type
function-type = ('extern' STRING)? 'fn' '(' (type (',' type)* ','?)? ')' ('->' type)?
type-args = '<' (type-arg (',' type-arg)* ','?)? '>'
type-arg = NAME type-args? '=' type / element-type
```

`??` in a type is two `?` operators. A `type-arg` with a name is allowed only for an interface. An `element-type` with `...` must be the last one of its list.

## Statements

```ebnf
block = '{' seps? (statement (seps statement)*)? seps? '}'
statement = local / local-function / deferred / assignment / expr
local = ('let' / 'var') binding (':' type)? '=' expr
local-function = annotation* function
deferred = ('defer' / 'errdefer') (assignment / expr)
assignment = target assign-op expr
target = unary
assign-op = '=' / '+=' / '-=' / '*=' / '/=' / '%=' / '&=' / '|=' / '^=' / '<<='
          / '+%=' / '-%=' / '*%=' / shift-right-assign

binding = '(' '...' NAME ','? ')'
        / '(' binding (',' binding)* (',' '...' NAME)? ','? ')'
        / path '{' NL* (binding-field (comma-or-nl binding-field)* comma-or-nl?)? '}'
        / NAME
binding-field = NAME (':' binding)?
```

`...` in a `binding` is allowed only in a `local`, in its outermost parentheses. An assignment is a statement and not an expression, so a `match` arm or a closure that assigns needs a block.

## Expressions

```ebnf
expr = closure / fallback

closure = captures? closure-params '=>' expr
captures = '[' '&' NAME (',' '&' NAME)* ','? ']'
closure-params = NAME / '(' (closure-param (',' closure-param)* ','?)? ')'
closure-param = binding (':' type)?

fallback = range ('??' fallback)?
range = '..=' logical-or / '..' logical-or?
      / logical-or (('..=' / '..') logical-or?)?
logical-or = logical-and ('||' logical-and)*
logical-and = comparison ('&&' comparison)*
comparison = bit-or (compare-op bit-or)?
compare-op = '==' / '!=' / '<=' / '>=' / '<' / '>'
bit-or = bit-xor ('|' bit-xor)*
bit-xor = bit-and ('^' bit-and)*
bit-and = shift ('&' shift)*
shift = sum (('<<' / shift-right) sum)*
sum = product (('+%' / '-%' / '+' / '-') product)*
product = cast (('*%' / '*' / '/' / '%') cast)*
cast = unary (('as!' / 'as') type-unary)*
unary = ('-' / '!' / '~' / '*' / '&' / 'const') unary / postfix

postfix = primary suffix*
suffix = '.' (NAME / INT / 'default')
       / type-args &after-type-args
       / struct-value
       / '(' args? ')'
       / '[' expr ']'
       / '?' / '!'
args = arg (',' arg)* ','?
arg = '...'? expr
after-type-args = '(' / ')' / '[' / ']' / '{' / '}' / '.' / ',' / ';' / ':' / '?'
                / '==' / '!=' / '|' / '^' / '&&' / '||' / '&' / NL / END
struct-value = '{' NL* (value-field (comma-or-nl value-field)* comma-or-nl?)? '}'
value-field = NAME (':' expr)?

primary = if / match / loop / jump / 'unchecked' block / block
        / INT / FLOAT / STRING / CSTRING / WSTRING / FSTRING / CHAR
        / 'true' / 'false' / 'uninit' / 'self' / 'Self' / 'default' / NAME
        / '.' NAME
        / '(' args? ')'
        / '[' args? ']'

if = 'if' condition block ('else' (if / block))?
condition = 'let' pattern '=' head / head
match = 'match' head '{' seps? (arm (seps arm)*)? seps? '}'
arm = 'case' pattern ('if' head)? '=>' expr
    / 'default' '=>' expr
loop = (NAME ':')? ('while' condition / 'for' '&'? binding 'in' head) block
jump = 'return' expr? / ('break' / 'continue') NAME?
```

An `arg` with `...` must be the last one of a tuple or a call. It is not allowed in an array.

`head` is an `expr` in which a `struct-value` or a `closure` can appear only inside parentheses, brackets, or a block. This decides two cases that could otherwise be read in two ways:

```
if a == Enemy { ... }          // the brace starts the block
match x {
    case y if ready => go(y)   // the arrow belongs to the arm, not to a closure
    default => {}
}
```

`shift-right` is `>` `>`, and `shift-right-assign` is `>` `>=`, with nothing between the tokens. `END` is the end of the file.

A range can leave out its start, its end, or both only as the whole expression inside `[` and `]`.

## Patterns

```ebnf
pattern = single-pattern ('|' single-pattern)*
single-pattern = range-pattern
               / literal
               / '(' pattern (',' pattern)* ','? ')'
               / '.' NAME payload?
               / path payload
               / '&'? NAME !'.' (':' type-unary)?
               / path
payload = '(' pattern (',' pattern)* ','? ')'
        / '{' NL* (pattern-field (comma-or-nl pattern-field)* comma-or-nl?)? '}'
pattern-field = NAME (':' pattern)?
range-pattern = range-end ('..=' / '..') range-end
range-end = literal / path
literal = '-'? (INT / FLOAT) / STRING / CHAR / 'true' / 'false'
```

A name without a `.` means a constant if it refers to one, and is a new variable otherwise. The specification lists [the places where it is always a new variable](spec.md#constants-in-patterns). A `path` without a `payload` can also be a variant, as in `Weapon.Unarmed`, or a constant, as in `raylib.KEY_UP` or `u8.MAX`.

A join in a pattern must be in parentheses, as in `case x: (Sword | Bow)`, because `|` separates alternatives.
