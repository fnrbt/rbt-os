// x86-64 BLV4 body emitter. R14=heap, R12=allocator, R13=eval stack.
// Word calls and the entry/exit templates are from the image compiler. A
// script and all its closures are emitted and relocated before publication.
#pragma once
static _Alignas(4096) byte js_code[32u<<20];
static unsigned js_used, pc, js_function_index=B4_FirstFunction;
static struct js_function *body;
static int depth, max_depth;
static unsigned exits, handlers, chain_end;
struct js_loop { unsigned stop, step, handlers; struct js_loop *outer; };
static struct js_loop *loop;
static void js_bytes(const byte *data, unsigned n) {
    if (n>sizeof js_code-pc) js_reject("code space exhausted");
    __builtin_memcpy(js_code+pc,data,n); pc+=n;
}
#define X(...) js_bytes((const byte[]){__VA_ARGS__},sizeof((const byte[]){__VA_ARGS__}))
#define TEMPLATE(name) js_bytes(b4_##name,sizeof b4_##name)
static void imm32(uint32_t n) { js_bytes((const byte *)&n,4); }
static void imm64(long n) { js_bytes((const byte *)&n,8); }
static void js_disp(long addr) { imm32(addr-B4_Heap); }
static void js_patch(unsigned site, unsigned n) { __builtin_memcpy(js_code+site,&n,4); }
static unsigned js_fixup(void) { unsigned site=pc; imm32(0); return site; }
static void js_here(unsigned site) { js_patch(site,pc-site-4); }
static unsigned js_jump(void) { X(0xe9); return js_fixup(); }
static unsigned js_jcc(byte condition) { X(0x0f,condition); return js_fixup(); }
static void js_back(unsigned target) { X(0xe9); imm32(target-pc-4); }
static void js_link(unsigned *chain) { X(0xe9); imm32(*chain); *chain=pc-4; }
static void js_resolve(unsigned chain) {
    while (chain) { unsigned next=u32(js_code+chain); js_here(chain); chain=next; }
}
static void js_effect(int slots) {
    depth+=slots;
    if (depth<0 || depth>16384) js_reject("eval stack limit");
    if (depth>max_depth) max_depth=depth;
}
static void js_word(long target, int effect) {
    if (!target) js_reject("unsupported baseline operation");
    X(0x49,0xbb); imm64(target); X(0x41,0xff,0xd3); // movabs r11; call r11
    js_effect(effect);
}
static void js_push_rax(void) { X(0x49,0x89,0x45,0,0x49,0x83,0xc5,8); js_effect(1); }
static void js_push(uint32_t n) { X(0xb8); imm32(n); js_push_rax(); }
static void js_drop(unsigned n) { X(0x49,0x83,0xed,n*8); js_effect(-(int)n); }
static void js_dup(unsigned distance) { X(0x49,0x8b,0x45,-8*distance); js_push_rax(); }
static void js_collapse(unsigned n) {
    if (n) { X(0x49,0x8b,0x45,0xf8); js_drop(n); X(0x49,0x89,0x45,0xf8); }
}
static void js_symbol(unsigned name, long word, int effect) {
    X(0xb8); imm32(name); js_word(word,effect);
}
static void js_named(unsigned name, long word, int effect) {
    X(0x49,0xb9); imm64(js_ic(name)); js_symbol(name,word,effect);
}
static void js_read_prop(unsigned name, int method) {
    if (name) js_named(name,method?B4_MethodNamedReadIC:B4_SemanticNamedReadIC,method);
    else {
        X(0x48,0xba); imm64(js_ic(0)); X(0xb8); imm32(0x40000000);
        js_word(method?B4_MethodValueRead:B4_SemanticRead,method-1);
    }
}
static void js_write_prop(unsigned name) {
    if (name) js_named(name,body->strict?B4_StrictNamedWriteIC:B4_SemanticNamedWriteIC,-1);
    else {
        X(0x49,0xb9); imm64(js_ic(0)); X(0xb8); imm32(0x40000000);
        js_word(body->strict?B4_StrictWriteIC:B4_SemanticWriteIC,-2);
    }
}
static unsigned js_branch(int truthy) {
    js_word(B4_js_not,0);
    js_drop(1); X(0x41,0x83,0x7d,0,B4_True);
    return js_jcc(truthy?0x85:0x84);
}
static unsigned js_short(unsigned op) {
    if (op==TQuestionQuestion) {
        // null and undefined are exactly the pair (bits & ~1) == 2.
        X(0x41,0x8b,0x45,0xf8,0x83,0xe0,0xfe,0x83,0xf8,2); return js_jcc(0x85);
    }
    js_dup(1); return js_branch(op==TOr);
}
static unsigned js_binding(unsigned scope, unsigned name) {
    for (;;) {
        for (unsigned i=js_bindings[js_bucket(scope,name)];i;i=jb[i].collision)
            if (jb[i].scope==scope && jb[i].name==name) return i;
        if (!scope) return 0;
        scope=jsc[scope].parent;
    }
}
static unsigned js_outer(unsigned fn) { return jsc[jsc[jf[fn].scope].parent].fn; }
static unsigned js_distance(unsigned binding) {
    unsigned n=0;
    for (unsigned fn=body-jf;fn!=jsc[jb[binding].scope].fn;fn=js_outer(fn)) ++n;
    return n;
}
static void js_load_env(unsigned levels, unsigned slot) {
    X(0x41,0xba); imm32(levels); X(0x41,0xb9); imm32(slot);
    js_word(B4_LoadEnvSlot,1);
}
static void js_store_env(unsigned levels, unsigned slot) {
    // Top of stack remains live. Environments are traced, including the
    // parent link, by the same collector that maintains [rbp-40].
    X(0x4d,0x8b,0x7d,0xf8,0x8b,0x55,0xd8); // r15=[r13-8]; edx=env
    for (unsigned i=0;i<levels;i++) X(0x41,0x8b,0x54,0x16,4);
    X(0x49,0x8d,0x94,0x16); imm32(8+4*slot); // rdx=&heap[env].slots[slot]
    X(0x44,0x89,0x3a); TEMPLATE(barrier);
}
static void js_value(unsigned index);
static void js_load(unsigned name, unsigned id, int typeof_mode) {
    if (jb[id].kind==TImport) js_value(jb[id].init);
    else if (!jb[id].scope) js_named(name,typeof_mode?B4_GlobalBindingTypeofReadIC:B4_GlobalBindingReadIC,1);
    else {
        js_load_env(js_distance(id),jb[id].slot);
        if (jb[id].kind==TLet || jb[id].kind==TConst) {
            X(0x41,0x83,0x7d,0xf8,7); unsigned ok=js_jcc(0x85);
            js_word(B4_BindingReferenceError,0); js_here(ok);
        }
    }
}
static void js_store(unsigned name, unsigned id, int init) {
    struct js_binding *v=jb+id;
    int lexical=v->kind==TLet || v->kind==TConst;
    if (v->kind==TImport) js_reject("assignment to import");
    if (!v->scope) {
        if (init && lexical) js_symbol(name,B4_GlobalLexicalInit,0);
        else {
            if (body->strict && !id) {
                // A strict assignment to an unresolvable reference throws.
                js_named(name,B4_GlobalBindingReadIC,1); js_drop(1);
            }
            js_named(name,B4_SemanticGlobalNamedWriteIC,0);
        }
    } else {
        if (!init && lexical) { js_load(name,id,0); js_drop(1); }
        if (!init && v->kind==TConst) js_word(B4_BindingTypeError,0);
        else if (!init && v->kind==J_SELF) { if (body->strict) js_word(B4_BindingTypeError,0); }
        else js_store_env(js_distance(id),v->slot);
    }
}
static void js_emit_statement(unsigned index);
static void js_intrinsic(unsigned slot, unsigned realm) {
    X(0x41,0x8b,0x86); js_disp(CONTEXT+slot);
    if (realm) { X(0x41,0x8b,0x84,0x06); imm32(8+4*(realm-1)); }
    js_push_rax();
}
static void js_call(int method, int count) {
    X(0x41,0xb8); imm32(count);
    js_word(method?B4_CallFromStack:B4_CallNoThisFromStack,-count-method);
}
static unsigned js_args(unsigned list) {
    unsigned count=0;
    for (unsigned i=list;i;i=jn[i].next) { js_value(i); ++count; }
    return count;
}
// Skip the whole unparenthesized chain, including key and argument effects.
// An optional method call tests the function below the preserved receiver.
static void js_optional(unsigned count) {
    X(0x41,0x8b,0x45,-8*count,0x83,0xe0,0xfe,0x83,0xf8,2);
    unsigned present=js_jcc(0x85);
    js_drop(count); js_push(3); js_link(&chain_end);
    js_effect(count-1); js_here(present);
}
static void js_reference(struct js_node *p) {
    js_value(p->a);
    if (p->d) js_optional(1);
    if (!p->b) js_value(p->c);
}
static void js_assign(struct js_node *n) {
    struct js_node *p=jn+n->b;
    if (p->kind!=TIdent && p->kind!=J_PROP) js_reject("invalid assignment target");
    unsigned slots=p->kind==J_PROP?(p->b?1:2):0;
    unsigned id=slots?0:js_binding(p->scope,p->a);
    int post=n->kind==J_POST, update=n->kind!=J_ASSIGN;
    if (slots) js_reference(p);
    if (n->a) {
        if (slots) {
            for (unsigned i=0;i<slots;i++) js_dup(slots);
            js_read_prop(p->b,0);
        } else js_load(p->a,id,0);
    }
    unsigned short_end=0;
    if (update) {
        js_word(B4_to_numeric,0);
        if (post) {
            // Insert a saved copy of the old value below the reference.
            js_dup(1);
            for (unsigned i=1;i<=slots;i++) X(0x49,0x8b,0x45,-8*(i+2),0x49,0x89,0x45,-8*(i+1));
            X(0x49,0x8b,0x45,0xf8,0x49,0x89,0x45,-8*(slots+2));
        }
        js_word(n->a==TPlusPlus?B4_js_increment:B4_js_decrement,0);
    } else if (n->a==TAnd || n->a==TOr || n->a==TQuestionQuestion) {
        short_end=js_short(n->a); js_drop(1); js_value(n->c);
    } else {
        js_value(n->c);
        if (n->a) js_word(js_ops[n->a].word,-1);
    }
    if (slots) js_write_prop(p->b); else js_store(p->a,id,0);
    if (post) js_drop(1);
    if (short_end) {
        unsigned done=js_jump(); js_here(short_end); js_effect(slots); js_collapse(slots); js_here(done);
    }
}
static void js_unary(struct js_node *n) {
    struct js_node *arg=jn+n->b;
    unsigned op=n->a;
    if (op==TPlusPlus || op==TMinusMinus) { js_assign(n); return; }
    if (op==TDelete) {
        if (arg->kind==J_PROP) {
            js_reference(arg);
            if (arg->b) js_push(JS_NAMES[arg->b].bits);
            js_word(B4_PropertyDeleteKey,-1);
        } else if (arg->kind==TIdent) {
            if (body->strict) js_reject("delete of strict identifier");
            if (jb[js_binding(arg->scope,arg->a)].scope) js_push(B4_False);
            else js_symbol(arg->a,B4_GlobalBindingDelete,1);
        } else { js_value(n->b); js_drop(1); js_push(B4_True); }
        return;
    }
    if (op==TTypeOf && arg->kind==TIdent) js_load(arg->a,js_binding(arg->scope,arg->a),1);
    else js_value(n->b);
    switch (op) {
    case TNot: js_word(B4_js_not,0); break;
    case TBitNot: js_word(B4_js_bitnot,0); break;
    case TPlus: js_word(B4_to_number_runtime,0); break;
    case TMinus: js_word(B4_js_neg_runtime,0); break;
    case TTypeOf: js_word(B4_Typeof,0); break;
    case TTemplateHead: js_word(B4_to_string,0); break;
    case TVoid: js_drop(1); js_push(3); break;
    default: js_reject("unsupported unary operation");
    }
}
static unsigned js_array_segment(unsigned first) {
    unsigned count=0;
    while (first && jn[first].kind!=J_SPREAD) {
        js_value(first);
        first=jn[first].next;
        ++count;
    }
    X(0x41,0xb8); imm32(count); js_word(B4_ArrayFromStack,1-(int)count);
    return first;
}
static void js_value(unsigned index) {
    js_enter();
    int before=depth;
    struct js_node *n=jn+index;
    unsigned a=n->a, b=n->b, c=n->c;
    js_location=n->offset;
    switch (n->kind) {
    case TIdent: js_load(a,js_binding(n->scope,a),0); break;
    case TUndefined: js_push(3); break;
    case TTrue: js_push(B4_True); break;
    case TFalse: js_push(B4_False); break;
    case TNull: js_push(2); break;
    case J_HOLE: js_push(7); break;
    case TString: js_push(JS_NAMES[a].bits); break;
    case J_LOCAL: js_load(jb[a].name,a,0); break;
    case J_RUNTIME: js_intrinsic(a,b); break;
    case J_SMI: js_push((a<<3)|1); break;
    case TNumber: {
        union { double d; uint64_t bits; } value={.bits=a|((uint64_t)b<<32)};
        if (value.d>=0 && value.d<=268435455 && value.d==(unsigned)value.d) js_push(((unsigned)value.d<<3)|1);
        else { X(0x48,0xbf); imm64(value.bits); js_word(B4_PushNumber,1); }
        break;
    }
    case TThis: {
        unsigned fn=body-jf, levels=0;
        while (jf[fn].arrow==1) { ++levels; fn=js_outer(fn); }
        if (fn) js_load_env(levels,0); else js_word(B4_PushGlobalThis,1);
        break;
    }
    case J_FUNC:
        X(0x41,0xba); imm32((jf[a].index<<3)|1); X(0x41,0xb9); imm32(jf[a].name?JS_NAMES[jf[a].name].bits:3);
        js_word(B4_FunctionObject,1); break;
    case J_ARRAY: {
        unsigned i=js_array_segment(a);
        while (i) {
            int spread=jn[i].kind==J_SPREAD;
            js_intrinsic(spread?B4_SpreadAppend:B4_ArrayAppend,0); js_dup(2);
            if (spread) { js_value(jn[i].a); i=jn[i].next; }
            else i=js_array_segment(i);
            js_call(0,2); js_drop(1);
        }
        break;
    }
    case J_NULL_OBJECT: case J_OBJECT:
        if (n->kind==J_NULL_OBJECT) { js_push(2); js_word(B4_Create,0); }
        else js_word(B4_SemanticObject,1);
        for (unsigned i=a;i;i=jn[i].next) {
            struct js_node *pair=jn+i;
            if (pair->kind==J_SPREAD || pair->kind==J_PROTO) {
                int spread=pair->kind==J_SPREAD;
                js_intrinsic(B4_Realm,1+(spread?B4_CopyDataProperties:B4_ObjectLiteralProto));
                js_dup(2); js_value(spread?pair->a:pair->c); js_call(0,2);
            } else if (pair->d || !pair->a) {
                js_intrinsic(pair->d?B4_DefineAccessor:B4_DefineData,0); js_dup(2);
                if (pair->a) js_push(JS_NAMES[pair->a].bits); else js_value(pair->b);
                if (pair->d==2) js_push(3);
                js_value(pair->c);
                if (pair->d==1) js_push(3);
                js_call(0,pair->d?4:3);
            } else {
                js_dup(1); js_push(JS_NAMES[pair->a].bits); js_value(pair->c);
                js_word(B4_Define,-2);
            }
            js_drop(1);
        }
        break;
    case J_CHAIN: {
        unsigned outer=chain_end; chain_end=0;
        js_value(a); js_resolve(chain_end); chain_end=outer;
        break;
    }
    case J_PROP: js_reference(n); js_read_prop(b,0); break;
    case J_CALL: case TNew: {
        int method=n->kind==J_CALL && jn[a].kind==J_PROP;
        if (method) { js_reference(jn+a); js_read_prop(jn[a].b,1); }
        else js_value(a);
        if (n->d) js_optional(1+method);
        int count=js_args(b);
        if (n->kind==TNew) {
            X(0x41,0xb8); imm32(count); X(0x48,0xba); imm64(js_ic(0));
            js_word(B4_ConstructNoThisFromStack,-count);
        } else js_call(method,count);
        break;
    }
    case J_BINARY:
        js_value(b);
        if (a==TAnd || a==TOr || a==TQuestionQuestion) {
            unsigned end=js_short(a); js_drop(1); js_value(c); js_here(end);
        } else { js_value(c); js_word(js_ops[a].word,-1); }
        break;
    case TQuestion: {
        js_value(a); unsigned no=js_branch(0);
        js_value(b); unsigned end=js_jump(); js_here(no); --depth; js_value(c); js_here(end); break;
    }
    case TComma: js_value(a); js_drop(1); js_value(b); break;
    case J_ASSIGN: case J_POST: js_assign(n); break;
    case J_UNARY: js_unary(n); break;
    default: js_reject("unsupported expression");
    }
    if (depth!=before+1) js_reject("unbalanced expression");
    --js_depth;
}
static void js_initialize(unsigned scope) {
    if (!scope) {
        static const long declare[]={B4_Declaration0,B4_Declaration1,B4_Declaration2,B4_Declaration3,B4_Declaration4};
        // GlobalDeclarationInstantiation validates the whole script before
        // installing any cell, creating a var, or running a function initializer.
        for (unsigned pass=0;pass<2;pass++) {
            for (unsigned i=jsc[scope].bindings;i;i=jb[i].next) {
                struct js_binding *v=jb+i;
                unsigned mode=v->kind==TVar?0:v->kind==TLet?1:2;
                js_symbol(v->name,declare[pass?mode+2:(mode!=0)],0);
                if (pass && !mode) js_symbol(v->name,B4_GlobalVarDeclare,0);
            }
        }
    } else {
        for (unsigned i=jsc[scope].bindings;i;i=jb[i].next) {
            struct js_binding *v=jb+i;
            if (v->kind==TLet || v->kind==TConst) {
                js_push(7); js_store_env(0,v->slot); js_drop(1);
            }
        }
    }
    for (unsigned i=jsc[scope].bindings;i;i=jb[i].next) {
        struct js_binding *v=jb+i;
        if (!v->init || v->kind==J_PARAM || v->kind==TImport) continue;
        js_value(v->init); js_store(v->name,i,1); js_drop(1);
    }
}
static void js_pop_handlers(unsigned count) {
    while (count--) {
        X(0x48,0x8b,0x14,0x24,0x49,0x89,0x96); js_disp(B4_Handler);
        X(0x48,0x83,0xc4,64);
    }
}
static void js_try(struct js_node *n) {
    // BaselineV4.emitPushExceptionHandlerInline: the generic unwinder jumps
    // through [rsp+8]. The compiler's own restore stub then jumps to [rsp+56].
    X(0x48,0x83,0xec,64,0x49,0x8b,0x96); js_disp(B4_Handler);
    X(0x48,0x89,0x14,0x24,0x48,0xba); imm64(B4_Catch);
    X(0x48,0x89,0x54,0x24,8,0x48,0x89,0x6c,0x24,16,0x49,0x8b,0x96); js_disp(B4_Roots);
    X(0x48,0x89,0x54,0x24,24,0x4c,0x89,0x6c,0x24,32,0x4c,0x89,0x74,0x24,40,0x4c,0x89,0x7c,0x24,48);
    X(0x48,0x8d,0x15); unsigned catch_target=js_fixup();
    X(0x48,0x89,0x54,0x24,56,0x49,0x89,0xa6); js_disp(B4_Handler);
    ++handlers; js_emit_statement(n->a); --handlers;
    js_pop_handlers(1); unsigned end=js_jump();
    js_here(catch_target); X(0x48,0x83,0xc4,64);
    if (n->b) { js_push_rax(); js_store_env(0,jb[n->b].slot); js_drop(1); }
    js_emit_statement(n->c); js_here(end);
}
static void js_emit_loop(struct js_node *n) {
    struct js_loop current={0,0,handlers,loop}; loop=&current;
    unsigned end=0, test=n->a, stmt=n->b;
    if (n->kind==TFor) {
        js_initialize(n->scope);
        if (n->a) js_emit_statement(n->a);
        test=n->b; stmt=n->d;
    }
    unsigned start=pc;
    if (n->kind!=TDo && test) { js_value(test); end=js_branch(0); }
    js_emit_statement(stmt);
    js_resolve(current.step);
    if (n->kind==TFor && n->c) { js_value(n->c); js_drop(1); }
    if (n->kind==TDo) { js_value(test); end=js_branch(0); }
    js_back(start);
    if (end) js_here(end);
    js_resolve(current.stop); loop=current.outer;
}
static void js_emit_statement(unsigned index) {
    js_enter();
    struct js_node *n=jn+index;
    unsigned a=n->a, b=n->b, c=n->c;
    js_location=n->offset;
    switch (n->kind) {
    case J_EMPTY: break;
    case J_BLOCK:
        js_initialize(n->scope);
        for (unsigned s=a;s;s=jn[s].next) js_emit_statement(s);
        break;
    case J_DECL:
        for (unsigned j=a;j;j=jn[j].next) {
            unsigned binding=jn[j].a;
            if (jn[j].b) js_value(jn[j].b);
            else if (jb[binding].kind==TVar) continue;
            else js_push(3);
            js_store(jb[binding].name,binding,1); js_drop(1);
        }
        break;
    case J_EXPR: js_value(a); js_drop(1); break;
    case TIf: {
        js_value(a); unsigned no=js_branch(0);
        js_emit_statement(b);
        if (c) { unsigned end=js_jump(); js_here(no); js_emit_statement(c); js_here(end); }
        else js_here(no);
        break;
    }
    case TFor: case TWhile: case TDo: js_emit_loop(n); break;
    case TBreak: case TContinue:
        if (!loop) js_reject("break or continue outside loop");
        js_pop_handlers(handlers-loop->handlers);
        js_link(n->kind==TBreak?&loop->stop:&loop->step); break;
    case TTry: js_try(n); break;
    case TThrow: js_value(a); js_word(B4_SemanticThrow,-1); break;
    case TReturn:
        if (a) js_value(a); else js_push(3);
        js_pop_handlers(handlers); js_link(&exits); --depth; break;
    default: js_reject("unsupported statement");
    }
    if (depth!=0) js_reject("unbalanced statement");
    --js_depth;
}
static void js_environment(unsigned fn) {
    if (fn) {
        X(0x8b,0x45,32,0x41,0x8b,0x44,0x06,16); // closure.env
    } else { X(0xb8); imm32(3); }
    X(0x48,0x89,0x45,0xd8);
    if (!body->slots) return;
    unsigned size=(8+body->slots*4+7)&~7;
    X(0x49,0x8d,0x84,0x24); imm32(size);
    X(0x49,0x3b,0x86); js_disp(B4_AllocEnd);
    unsigned room=js_jcc(0x86);
    js_word(fn?B4_Collect:B4_CollectPage,0);
    js_here(room);
    // Baseline environments are packed objects: header, parent, values.
    X(0x4c,0x89,0xe0,0x4c,0x29,0xf0,0x41,0xc7,0x04,0x24); imm32(0x4302|((body->slots+1)<<16));
    X(0x8b,0x4d,0xd8,0x41,0x89,0x4c,0x24,4,0x48,0x89,0x45,0xd8);
    X(0x49,0x8d,0x7c,0x24,8,0xb9); imm32(body->slots); X(0xb8); imm32(3); X(0xf3,0xab);
    X(0x49,0x81,0xc4); imm32(size); X(0x4d,0x89,0xa6); js_disp(B4_AllocPtr);
    if (!fn) return;
    for (unsigned i=jsc[body->scope].bindings;i;i=jb[i].next) {
        struct js_binding *v=jb+i;
        if (v->kind==J_PARAM) {
            X(0x48,0x81,0x7d,24); imm32(v->init+2); unsigned missing=js_jcc(0x82);
            X(0x8b,0x85); imm32(40+8*v->init); js_push_rax();
            js_store_env(0,v->slot); js_drop(1); js_here(missing);
        } else if (v->kind==J_SELF) {
            X(0x8b,0x45,32); js_push_rax(); js_store_env(0,v->slot); js_drop(1);
        }
    }
    if (body->arrow!=1) {
        X(0x8b,0x45,16); js_push_rax();
        if (!body->strict) js_word(B4_js_sloppy_this,0);
        js_store_env(0,0); js_drop(1);
    }
}
static void js_body(unsigned fn) {
    body=jf+fn; body->entry=pc;
    depth=max_depth=0; exits=handlers=chain_end=0; loop=0;
    TEMPLATE(frame);
    X(0x48,0x81,0xec); unsigned reserve=js_fixup();
    X(0x49,0x89,0xe5,0x4c,0x89,0x6d,0xd0); // r13=rsp; EvalBase
    X(0x31,0xc0,0x48,0x89,0x45,0xc8,0x48,0x89,0x45,0xc0,0x48,0x89,0x45,0xd8);
    // Every binding lives in the traced environment: no extra local table.
    X(0x49,0x8b,0x86); js_disp(B4_Current); X(0x48,0x89,0x45,0xb8);
    X(0x49,0xc7,0x86); js_disp(B4_Current); imm32(fn?body->index:UINT32_MAX);
    X(0x49,0x3b,0xa6); js_disp(B4_StackLimit); unsigned fits=js_jcc(0x83);
    js_word(B4_StackOverflow,0); js_here(fits);
    js_environment(fn);
    js_initialize(body->scope);
    unsigned s=body->body;
    while (s && (fn || jn[s].next || jn[s].kind!=J_EXPR)) {
        js_emit_statement(s); s=jn[s].next;
    }
    if (s) js_value(jn[s].a); else js_push(3);
    js_resolve(exits);
    X(0x49,0x8b,0x45,0xf8,0x4c,0x8b,0x5d,0xb8,0x4d,0x89,0x9e); js_disp(B4_Current);
    X(0x4d,0x89,0xa6); js_disp(B4_AllocPtr); TEMPLATE(return);
    js_patch(reserve,(48+8*(max_depth+8)+15)&~15);
}
static long js_publish(void) {
    pc=js_used;
    if (js_nf>=0x10000000u-js_function_index) js_reject("function table limit");
    for (unsigned i=1;i<=js_nf;i++) jf[i].index=js_function_index+i-1;
    // Entry is the native context-taking callable used by the current-stack
    // browser_execute_{page,classic}_script adapter. Keep its outer EntryRBP.
    TEMPLATE(entry);
    X(0x49,0x83,0xbe); js_disp(B4_EntryRBP); X(0); unsigned outer=js_jcc(0x85);
    X(0x49,0x89,0xae); js_disp(B4_EntryRBP); js_here(outer);
    X(0x48,0x83,0xec,8,0xe8); unsigned target=js_fixup();
    X(0x48,0x83,0xc4,8); TEMPLATE(exit); js_here(target);
    for (unsigned i=0;i<=js_nf;i++) js_body(i);
    long entry=(long)(js_code+js_used);
    unsigned next=(pc+4095)&~4095u;
    if (call(10,entry,next-js_used,5)) js_reject("cannot seal native code");
    long intervals=JS_CELL(B4_IntervalCount);
    if (intervals<65536) {
        JS_CELL(B4_Intervals+intervals*16)=entry;
        JS_CELL(B4_Intervals+intervals*16+8)=(long)(js_code+pc);
        ++JS_CELL(B4_IntervalCount);
    }
    for (unsigned i=1;i<=js_nf;i++) {
        struct js_function *f=jf+i;
        uint32_t *meta=(uint32_t *)(B4_Metadata+16L*f->index);
        meta[0]=f->params | (f->arrow?B4_Arrow:B4_Ordinary | (f->strict?0:B4_Sloppy));
        meta[1]=f->end-f->start;
        JS_CELL((long)(meta+2))=f->source?(long)(f->source+f->start):0;
        JS_CELL(B4_Functions+8L*f->index)=(long)(js_code+f->entry);
    }
    js_function_index+=js_nf;
    js_used=next;
    return entry;
}
#undef X
#undef TEMPLATE
