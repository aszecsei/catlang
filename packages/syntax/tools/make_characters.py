"""Write src/character_ranges.cat, which says what characters are letters or digits in Unicode.

The tables are those of the Unicode version of this Python, which the first line of the file names. The compiler in F# uses the
version of .NET 10, which is the same one: 16.0.

Usage: python tools/make_characters.py
"""
import unicodedata
from pathlib import Path

FILE = Path(__file__).resolve().parent.parent / "src/character_ranges.cat"
# A name contains only characters whose code point has 16 bits.
LAST = 0xFFFF


def ranges(is_wanted):
    """The first and the last character of each range."""
    found = []
    for code in range(0x80, LAST + 1):
        if not is_wanted(unicodedata.category(chr(code))):
            continue
        if found and found[-1][1] == code - 1:
            found[-1][1] = code
        else:
            found.append([code, code])
    return found


def table(name, comment, found):
    lines, line = [], "   "
    for first, last in found:
        entry = f" (0x{first:04X}, 0x{last:04X}),"
        if len(line) + len(entry) > 125:
            lines.append(line)
            line = "   "
        line += entry
    text = "\n".join([*lines, line]).removesuffix(",")
    return f"/// {comment}\nlet {name}: []const (u16, u16) = [\n{text}\n]\n"


def main():
    letters = table("LETTERS", "The first and the last letter of each range after ASCII.", ranges(lambda c: c[0] == "L"))
    digits = table("DIGITS", "The same for decimal digits.", ranges(lambda c: c == "Nd"))
    head = f"// Written by tools/make_characters.py from Unicode {unicodedata.unidata_version}. Do not edit it.\n"
    FILE.write_text("\n".join([head, letters, digits]), encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
