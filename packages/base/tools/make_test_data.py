"""Writes the files in tests/data. Python calculates with integers and fractions of any size, so its results are exact."""
import random
import struct
from fractions import Fraction
from pathlib import Path

random.seed(1)
FOLDER = Path(__file__).resolve().parent.parent / "tests/data"


def write(name, lines):
    (FOLDER / name).write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")


def number():
    """An integer of any size. Many have long runs of equal bits, which is where a carry goes wrong."""
    bits = random.choice([0, 1, 8, 31, 32, 33, 63, 64, 65, 95, 96, 128, 200, 400])
    kind = random.randrange(4)
    if kind == 0:
        n = (1 << bits) + random.randint(-2, 2)
    elif kind == 1:
        n = sum(random.choice([0, 1, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFE, 0xFFFFFFFF]) << 32 * i for i in range(bits // 32 + 1))
    else:
        n = random.getrandbits(bits) if bits else 0
    return random.choice([1, -1]) * abs(n)


def divide(a, b):
    quotient = abs(a) // abs(b) * (1 if (a < 0) == (b < 0) else -1)
    return quotient, a - quotient * b


def integers():
    for _ in range(600):
        a, b, shift = number(), number(), random.choice([0, 1, 31, 32, 33, 63, 64, 65, 100])
        quotient, rest = divide(a, b) if b else (0, 0)
        bits = random.choice([1, 7, 8, 16, 32, 63, 64])
        unsigned = a & (1 << bits) - 1
        signed = unsigned - (1 << bits) if unsigned >> bits - 1 else unsigned
        yield " ".join(map(str, [a, b, a + b, a - b, a * b, quotient, rest, a & b, a | b, a ^ b, shift, a << shift, a >> shift, bits,
                                 unsigned, signed, f"{abs(a):x}"]))


def rounded(value, precision, lowest, limit):
    """The bits of the number that is nearest to a fraction, or None if it is too large."""
    if value == 0:
        return 0
    last = max(value.numerator.bit_length() - value.denominator.bit_length() - precision - 1, lowest)
    while value / Fraction(2) ** last >= 1 << precision:
        last += 1
    kept = round(value / Fraction(2) ** last)  # to the even one of two
    bits = kept + (last - lowest << precision - 1)
    return None if bits > limit else bits


def exact_text(value):
    """All digits of a number whose denominator is a power of two."""
    places = value.denominator.bit_length() - 1
    digits = str(value.numerator * 5**places).rjust(places + 1, "0")
    return digits if places == 0 else digits[:-places] + "." + digits[-places:]


def value_of(bits, precision, lowest):
    fraction, exponent = bits & (1 << precision - 1) - 1, bits >> precision - 1
    if exponent:
        fraction, exponent = fraction | 1 << precision - 1, exponent - 1
    return fraction * Fraction(2) ** (exponent + lowest)


def floats():
    texts = ["0", "0.0", "0e999999999999", "1", "1_000.5e-3", "00012.50", "1e23", "9007199254740993", "1e400", "1e-400", "123456789012345678901234567890",
             "2.2250738585072011e-308", "2.4703282292062327e-324", "2.4703282292062328e-324", "7.038531e-26", "3.4028235677973366e38",
             "3.4028235677973365e38", "1.7976931348623158e308", "1.7976931348623159e308", "7.0064923216240853e-46", "7.0064923216240854e-46",
             "1" + "0" * 400 + "e-400", "0." + "0" * 400 + "1e401", "1" + "0" * 900 + "1e-901"]
    for precision, lowest, highest in ((53, -1074, 0x7FEFFFFFFFFFFFFF), (24, -149, 0x7F7FFFFF)):
        for _ in range(120):
            bits = random.choice([random.randrange(highest), random.randrange(1 << precision), random.randrange(1, 40)])
            low, high = (value_of(b, precision, lowest) for b in (bits, bits + 1))
            # The middle of two numbers, and the nearest numbers on both sides of it.
            middle = exact_text((low + high) / 2)
            middle = middle if "." in middle else middle + ".0"
            texts += [middle, middle + "0" * 5 + "1", middle.rstrip("0")[:-1] + str(int(middle.rstrip("0")[-1:].replace(".", "0")) - 1) + "9" * 5
                      if middle.rstrip("0")[-1] != "." else middle]
        for _ in range(150):
            digits = random.choice([1, 5, 9, 17, 19, 20, 25])
            texts.append(f"{random.randrange(10**digits)}e{random.randint(-345 if precision == 53 else -60, 290 if precision == 53 else 20)}")
    for text in texts:
        value = Fraction(text.replace("_", "") if not text.startswith("0e") else "0")
        double, single = rounded(value, 53, -1074, 0x7FEFFFFFFFFFFFFF), rounded(value, 24, -149, 0x7F7FFFFF)
        if double is not None:
            assert struct.unpack("<Q", struct.pack("<d", float(text)))[0] == double, text
        yield f"{text} {'none' if double is None else double} {'none' if single is None else single}"


FOLDER.mkdir(parents=True, exist_ok=True)
write("integers.txt", integers())
write("floats.txt", floats())
