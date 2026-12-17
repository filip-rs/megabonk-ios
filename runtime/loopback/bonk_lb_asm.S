// bonk_lb_asm.S: x86-64 SysV boundary code for the Linux loopback runtime.
//
// Translated code keeps its guest stack in a separate per-thread region and runs its C++ frames on the native
// stack. Both directions copy a fixed window of stack arguments between the two stacks. Both functions have
// ordinary frames with CFI, so C++ exceptions unwind through them.
//
// BonkCpu layout: gpr[16] at 0 (rax rcx rdx rbx rsp rbp rsi rdi r8..r15), rflags 128, target 136, xmm[16] at 144.

#define STACK_ARG_QWORDS 16

    .text

// void bonk_native_call(BonkCpu* cpu, u64 target)
// Calls a native function with the guest argument registers and the first STACK_ARG_QWORDS guest stack arguments,
// then stores rax/rdx/xmm0/xmm1 back into cpu.
    .globl bonk_native_call
    .type bonk_native_call, @function
bonk_native_call:
    .cfi_startproc
    push %rbp
    .cfi_def_cfa_offset 16
    .cfi_offset %rbp, -16
    mov %rsp, %rbp
    .cfi_def_cfa_register %rbp
    push %rbx
    .cfi_offset %rbx, -24
    push %r12
    .cfi_offset %r12, -32
    mov %rdi, %rbx
    mov %rsi, %r12
    sub $(STACK_ARG_QWORDS * 8), %rsp
    mov 32(%rbx), %rax              // guest rsp (points at the guest return address)
    .irp i, 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15
    mov (8 + 8 * \i)(%rax), %rcx
    mov %rcx, (8 * \i)(%rsp)
    .endr
    movdqu 144(%rbx), %xmm0
    movdqu 160(%rbx), %xmm1
    movdqu 176(%rbx), %xmm2
    movdqu 192(%rbx), %xmm3
    movdqu 208(%rbx), %xmm4
    movdqu 224(%rbx), %xmm5
    movdqu 240(%rbx), %xmm6
    movdqu 256(%rbx), %xmm7
    mov 56(%rbx), %rdi
    mov 48(%rbx), %rsi
    mov 16(%rbx), %rdx
    mov 8(%rbx), %rcx
    mov 64(%rbx), %r8
    mov 72(%rbx), %r9
    mov 0(%rbx), %rax
    call *%r12
    mov %rax, 0(%rbx)
    mov %rdx, 16(%rbx)
    movdqu %xmm0, 144(%rbx)
    movdqu %xmm1, 160(%rbx)
    lea -16(%rbp), %rsp
    pop %r12
    pop %rbx
    pop %rbp
    .cfi_def_cfa %rsp, 8
    ret
    .cfi_endproc
    .size bonk_native_call, . - bonk_native_call

// Entry from native code into a translated function. Reached from a per-function stub with r11 = translated
// function. Saves the argument registers in a block on the native stack and calls
// bonk_entry_c(SaveArea*, u64* nativeStackArgs), which writes the results back into the same block.
// SaveArea: rdi 0, rsi 8, rdx 16, rcx 24, r8 32, r9 40, rax 48, r11 56, xmm0..7 at 64..176.
    .globl bonk_entry
    .type bonk_entry, @function
bonk_entry:
    .cfi_startproc
    push %rbp
    .cfi_def_cfa_offset 16
    .cfi_offset %rbp, -16
    mov %rsp, %rbp
    .cfi_def_cfa_register %rbp
    sub $192, %rsp
    mov %rdi, 0(%rsp)
    mov %rsi, 8(%rsp)
    mov %rdx, 16(%rsp)
    mov %rcx, 24(%rsp)
    mov %r8, 32(%rsp)
    mov %r9, 40(%rsp)
    mov %rax, 48(%rsp)
    mov %r11, 56(%rsp)
    movdqu %xmm0, 64(%rsp)
    movdqu %xmm1, 80(%rsp)
    movdqu %xmm2, 96(%rsp)
    movdqu %xmm3, 112(%rsp)
    movdqu %xmm4, 128(%rsp)
    movdqu %xmm5, 144(%rsp)
    movdqu %xmm6, 160(%rsp)
    movdqu %xmm7, 176(%rsp)
    mov %rsp, %rdi
    lea 16(%rbp), %rsi
    call bonk_entry_c
    mov 48(%rsp), %rax
    mov 16(%rsp), %rdx
    movdqu 64(%rsp), %xmm0
    movdqu 80(%rsp), %xmm1
    leave
    .cfi_def_cfa %rsp, 8
    ret
    .cfi_endproc
    .size bonk_entry, . - bonk_entry

    .section .note.GNU-stack, "", @progbits
