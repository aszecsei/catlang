"""Writes src/powers.cat, the powers of ten that reading and writing floating-point numbers needs.

Each power is a number of 128 bits whose highest bit is 1, rounded down. The exponent of two is not stored, because
`power_exponent` in src/numbers.cat computes it.
"""

from pathlib import Path

LOWEST = -348
HIGHEST = 347


def significand(exponent):
    """The first 128 bits of 10**exponent."""
    if exponent >= 0:
        power = 10**exponent
        shift = power.bit_length() - 128
        return power >> shift if shift >= 0 else power << -shift
    power = 10**-exponent
    bits = 128 + power.bit_length() - 1
    result = (1 << bits) // power
    # The first attempt is one bit short, unless the power of ten is a power of two.
    return result if result.bit_length() == 128 else (1 << bits + 1) // power


lines = [
    "// Written by tools/make_powers.py. Do not edit.",
    "",
    f"let LOWEST_POWER: i32 = {LOWEST}",
    f"let HIGHEST_POWER: i32 = {HIGHEST}",
    "",
    "/// The high and the low half of each power, from the lowest to the highest one.",
    f"let POWERS: [{2 * (HIGHEST - LOWEST + 1)}]u64 = [",
]
for exponent in range(LOWEST, HIGHEST + 1):
    value = significand(exponent)
    assert value.bit_length() == 128
    high, low = value >> 64, value & (1 << 64) - 1
    # Writing adds 1 to the low half, which must not reach the high half.
    assert low != (1 << 64) - 1
    lines.append(f"    0x{high:016X}, 0x{low:016X}{',' if exponent < HIGHEST else ''}  // {exponent}")
lines.append("]")

target = Path(__file__).parent.parent / "src" / "powers.cat"
target.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
