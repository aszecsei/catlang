/* Where the parts of a game belong in the memory of a Game Boy Advance. */
ENTRY(_start)

MEMORY {
    rom : ORIGIN = 0x08000000, LENGTH = 32M
    /* Fast memory in the processor, and more memory outside of it. */
    iwram : ORIGIN = 0x03000000, LENGTH = 32K
    ewram : ORIGIN = 0x02000000, LENGTH = 256K
}

SECTIONS {
    .text : {
        KEEP(*(.start))
        /* The console reads the header directly after start.s. The game makes it with `gba.header`. */
        __header_start = .;
        KEEP(*(.header))
        __header_end = .;
        *(.text .text.*)
        *(.rodata .rodata.*)
        . = ALIGN(4);
    } > rom

    .ARM.exidx : { *(.ARM.exidx*) } > rom

    /* Global variables run in fast memory, and start.s copies their first values there. So it does with functions that have
       `@section(".iwram")`. */
    .data : ALIGN(4) {
        __data_start = .;
        *(.iwram .iwram.*)
        *(.data .data.*)
        . = ALIGN(4);
        __data_end = .;
    } > iwram AT > rom
    __data_load = LOADADDR(.data);

    .bss (NOLOAD) : ALIGN(4) {
        __bss_start = .;
        *(.bss .bss.*)
        *(COMMON)
        . = ALIGN(4);
        __bss_end = .;
    } > iwram

    __heap_start = ORIGIN(ewram);
    __heap_end = ORIGIN(ewram) + LENGTH(ewram);

    /DISCARD/ : { *(.comment) *(.note*) }
}

ASSERT(__header_start == 0x080000A0, "the header is not where the console reads it")
ASSERT(__header_end - __header_start == 32, "the game needs one header. The function `header` in index.cat shows how to make it")
/* The stack grows down from the end of the fast memory. */
ASSERT(__bss_end < 0x03007000, "the global variables leave no space for the stack")
