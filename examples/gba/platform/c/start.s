@ The first code that runs. It prepares the memory and calls `main`.
    .section .start, "ax", %progbits
    .arm
    .global _start
_start:
    b begin
    @ Here is Nintendo's logo, which a real console compares with its own. `gbafix` adds it. Emulators do not need it.
    .space 156

    .section .text.begin, "ax", %progbits
    .arm
    .align 2
    .type begin, %function
begin:
    @ Interrupts have a stack of their own.
    mov r0, #0x12
    msr cpsr_c, r0
    ldr sp, =0x03007FA0
    mov r0, #0x1F
    msr cpsr_c, r0
    ldr sp, =0x03007F00

    @ Copy the first values of the global variables.
    ldr r0, =__data_start
    ldr r1, =__data_end
    ldr r2, =__data_load
1:  cmp r0, r1
    ldrlo r3, [r2], #4
    strlo r3, [r0], #4
    blo 1b

    @ The other ones start as zeros.
    ldr r0, =__bss_start
    ldr r1, =__bss_end
    mov r3, #0
2:  cmp r0, r1
    strlo r3, [r0], #4
    blo 2b

    ldr r2, =main
    mov lr, pc
    bx r2
    @ `main` has ended, and there is nothing to go back to.
3:  b 3b
    .pool
