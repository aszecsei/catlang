# RFCs

An RFC (request for comments) proposes a change to CatLang before anybody builds it. It says which problem the change solves, how the change would work, and what it costs. Read these documents to learn what may come, or why something was decided. For the language as it is today, read the [specification](../spec.md).

| RFC | Status |
| --- | --- |
| [0001: Member Type Parameters](0001-member-type-parameters.md) | Implemented |
| [0002: Platforms](0002-platforms.md) | Implemented |
| [0003: Const Expressions](0003-const-expressions.md) | Implemented |
| [0004: Bits](0004-bits.md) | Implemented |
| [0005: Constants in Patterns](0005-constants-in-patterns.md) | Implemented |
| [0006: Free](0006-free.md) | Implemented |
| [0007: Owned Type Arguments](0007-owned-type-arguments.md) | Draft |
| [0008: SIMD](0008-simd.md) | Draft |
| [0009: Scoped Variables](0009-scoped-variables.md) | Draft |
| [0010: Thread Variables](0010-thread-variables.md) | Implemented |
| [0011: Big and Fixed-Point Numbers](0011-big-and-fixed-point-numbers.md) | Draft |
| [0012: Type Parameter Packs](0012-type-parameter-packs.md) | Implemented |

## Status

| Status | Meaning |
| --- | --- |
| Draft | the proposal is being discussed, and can still change |
| Accepted | the change is wanted, but `catc` does not have it yet |
| Implemented | `catc` has it, and the specification describes it |
| Rejected | the change is not wanted. The RFC says why |

## When to write one

Write an RFC for a change that programs can see, and that is hard to take back: new syntax, a new rule for types, or a different meaning of existing code. A mistake in the compiler, a clearer message, or a new function in `std` only needs an issue or a pull request.

## How to write one

1. Copy the outline below to `docs/rfcs/<number>-<name>.md`, with the next free number.
2. Add the RFC to the table above, with the status Draft.
3. Open a pull request. Merging it adds the draft to this section, and does not accept the proposal.
4. Decide the open questions, and set the status to Accepted or Rejected, with the reason.
5. The pull request that implements the change also describes it in the specification, and sets the status to Implemented. From then on, the specification counts, and the RFC only explains the decision.

```markdown
# RFC 0000: Name of the Change

**Status:** Draft

The change in two or three sentences, with a short example.

## Problem

What is hard or impossible today, with code that shows it.

## Proposal

The rules, precise enough to build them. Which code is accepted, and which is an error?

## Costs

What becomes harder to learn, to read, or to compile.

## Alternatives

Other solutions, also the one of changing nothing, and why this one is better.

## Open questions

What has to be decided before the RFC can be accepted.
```

Code that `catc` does not accept yet needs the language `catlang` after the three backticks. The tests skip these blocks, but check that all blocks without a language parse.
