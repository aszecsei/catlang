@ Divisions that give the result and the rest in registers, which C cannot express. numbers.c does the work.
@ On this processor, `pop {pc}` stays in Thumb code, so only Thumb code can call these. ARM code would need `bx`.
    .syntax unified
    .thumb

    @ The result is in r0, and the rest in r1.
    .macro narrow name, function
    .section .text.\name, "ax", %progbits
    .align 2
    .global \name
    .thumb_func
\name:
    push {r7, lr}
    sub sp, #8
    mov r2, sp
    bl \function
    ldr r1, [sp]
    add sp, #8
    pop {r7, pc}
    .endm

    @ The result is in r0 and r1, and the rest in r2 and r3.
    .macro wide name, function
    .section .text.\name, "ax", %progbits
    .align 2
    .global \name
    .thumb_func
\name:
    push {r7, lr}
    sub sp, #16
    add r7, sp, #8
    str r7, [sp]
    bl \function
    ldr r2, [sp, #8]
    ldr r3, [sp, #12]
    add sp, #16
    pop {r7, pc}
    .endm

    narrow __aeabi_uidivmod, gba_divide
    narrow __aeabi_idivmod, gba_divide_signed
    wide __aeabi_uldivmod, gba_divide_wide
    wide __aeabi_ldivmod, gba_divide_wide_signed
