// Native port of the classic-script productions in Js.Lang.Lexer/Parser.
// Token kinds, spellings, identifier classes, operator precedence and the
// mapping to the baseline backend are generated from the compiler assembly.
#pragma once
#define JS_INPUT (1u<<20)
#define JS_NODES (1u<<18)
#define JS_DEPTH 384
static uint16_t js_text[JS_INPUT+4], js_cooked[JS_INPUT+1];
static unsigned js_length;
struct js_tok { unsigned kind, name, start, end, newline; double number; };
static struct js_tok js_tokens[JS_NODES+3];
static unsigned jt;
#define TOK js_tokens[jt]
static int js_line(unsigned c) { return c==10 || c==13 || c==0x2028 || c==0x2029; }
static int js_space(unsigned c) {
    return (c>=9 && c<=13) || c==32 || c==160 || c==0xfeff || c==0x1680 ||
           (c>=0x2000 && c<=0x200a) || js_line(c) || c==0x202f || c==0x205f || c==0x3000;
}
static unsigned js_codepoint(unsigned i) {
    unsigned c = js_text[i], d = js_text[i+1];
    if (c>=0xd800 && c<=0xdbff && d>=0xdc00 && d<=0xdfff) return 0x10000 + ((c-0xd800)<<10) + d-0xdc00;
    return c;
}
static unsigned js_id_class(unsigned c) {
    if (c<128) return ((c|32)>='a' && (c|32)<='z') || c=='_' || c=='$' ? 2 : c>='0' && c<='9';
    unsigned lo=0, hi=JS_LEN(js_id_ranges)-1;
    while (lo<hi) {
        unsigned m=(lo+hi)/2;
        if (c>js_id_ranges[m].last) lo=m+1; else hi=m;
    }
    return js_id_ranges[lo].kind;
}
static int js_matches(const uint16_t *s, unsigned n, const char *key) {
    unsigned i=0;
    while (i<n && key[i] && s[i]==(unsigned char)key[i]) ++i;
    return i==n && !key[i];
}
static int js_name_is(unsigned name, const char *key) {
    const byte *str = (const byte *)(B4_Heap + JS_NAMES[name].bits);
    return js_matches((const uint16_t *)(str+STRING_DATA),u32(str)>>8,key);
}
static unsigned js_digit(unsigned c) {
    if (c>='0' && c<='9') return c-'0';
    c |= 32;
    return c>='a' && c<='f' ? c-'a'+10 : 99;
}
static unsigned js_escape_char(unsigned *pos) {
    unsigned c = js_text[(*pos)++];
    switch (c) {
    case 'n': return 10;
    case 'r': return 13;
    case 't': return 9;
    case 'f': return 12;
    case 'v': return 11;
    case 'b': return 8;
    case '0': if (js_digit(js_text[*pos])>=10) return 0; break;
    case 'x': case 'u': {
        unsigned digits=c=='x'?2:4, value=0;
        if (c=='u' && js_text[*pos]=='{') {
            ++*pos;
            if (js_text[*pos]=='}') js_reject("empty Unicode escape");
            while (js_text[*pos]!='}') {
                unsigned v=js_digit(js_text[(*pos)++]);
                if (v>=16 || (value=value*16+v)>0x10ffff) js_reject("Unicode escape");
            }
            ++*pos;
        } else while (digits--) {
            unsigned v=js_digit(js_text[(*pos)++]);
            if (v>=16) js_reject("hex escape");
            value=value*16+v;
        }
        return value;
    }
    default: if (js_digit(c)>=10) return c;
    }
    js_reject("legacy numeric escape");
}
static void js_put_char(uint16_t *out, unsigned *pos, unsigned cp) {
    if (cp>65535) {
        cp-=65536;
        out[(*pos)++] = 0xd800+(cp>>10);
        cp=0xdc00+(cp&1023);
    }
    out[(*pos)++] = cp;
}
static double js_number(unsigned *pos) {
    unsigned i=*pos, base=10, nd=0;
    if (js_text[i]=='0') {
        unsigned b=js_text[i+1]|32;
        base=b=='x'?16:b=='b'?2:b=='o'?8:10;
        if (base!=10) i+=2;
        else if (js_digit(b)<10) js_reject("legacy numeric literal");
    }
    double value=0;
    int exponent=0, fraction=0;
    for (;;) {
        unsigned c=js_text[i], d=js_digit(c);
        if (d<base) {
            ++nd;
            if (base==10 && value>1e18) ++exponent;
            else value=value*base+d;
            exponent-=fraction;
        } else if (base==10 && !fraction && c=='.') fraction=1;
        else if (c!='_' || !nd || js_digit(js_text[i-1])>=base || js_digit(js_text[i+1])>=base) break;
        ++i;
    }
    if (!nd) js_reject("numeric literal");
    if (base==10 && (js_text[i]|32)=='e') {
        int sign=1, e=0;
        ++i;
        if (js_text[i]=='+' || js_text[i]=='-') sign=js_text[i++]=='-'?-1:1;
        if (js_digit(js_text[i])>=10) js_reject("numeric exponent");
        while (js_digit(js_text[i])<10) {
            if (e<10000000) e=e*10+js_text[i]-'0';
            ++i;
        }
        exponent+=sign*e;
    }
    if (js_id_class(js_codepoint(i))) js_reject("invalid number or unsupported BigInt");
    if (value!=0) {
        while (exponent < -300 && value!=0) { value/=1e300; exponent+=300; }
        double factor=1, power=10;
        for (unsigned e=exponent<0?-exponent:exponent; e; e>>=1,power*=power) if (e&1) factor*=power;
        value=exponent<0 ? value/factor : value*factor;
    }
    *pos=i;
    return value;
}
static unsigned js_decode(const byte *src, long size, uint16_t *out) {
    if (size<0 || size>JS_INPUT) js_reject("source limit");
    unsigned n=0;
    for (long p=0; p<size;) {
        unsigned cp=src[p++];
        if (cp>=128) {
            if (cp<194 || cp>244) js_reject("invalid UTF-8");
            int extra=cp<224?1:cp<240?2:3;
            cp&=63>>extra;
            unsigned min=extra==1?128:extra==2?2048:65536;
            while (extra--) {
                if (p>=size || (src[p]&192)!=128) js_reject("invalid UTF-8");
                cp=(cp<<6)|(src[p++]&63);
            }
            if (cp<min || cp>0x10ffff || (cp>=0xd800 && cp<=0xdfff)) js_reject("invalid UTF-8");
        }
        js_put_char(out,&n,cp);
    }
    return n;
}
static unsigned js_utf8_name(const byte *src, long size) {
    unsigned n=js_decode(src,size,js_cooked);
    return js_intern(js_cooked,n);
}
static void js_lex(const byte *src, long size) {
    js_location=0;
    js_length=js_decode(src,size,js_text);
    for (unsigned k=0;k<4;k++) js_text[js_length+k]=0;
    unsigned i=0,n=0,nl=0,braces=0,templates=0,template_depth[JS_DEPTH];
    while (i<js_length) {
        unsigned c=js_text[i], d=js_text[i+1];
        js_location=i;
        if (js_space(c)) { nl|=js_line(c); ++i; continue; }
        if ((c=='/' && d=='/') || (!i && c=='#' && d=='!')) {
            while (i<js_length && !js_line(js_text[i])) ++i;
            continue;
        }
        if (c=='/' && d=='*') {
            i+=2;
            while (i<js_length && !(js_text[i]=='*' && js_text[i+1]=='/')) nl|=js_line(js_text[i++]);
            if (i>=js_length) js_reject("unterminated comment");
            i+=2;
            continue;
        }
        if (n==JS_NODES) js_reject("token limit");
        struct js_tok *t=js_tokens+n++;
        *t=(struct js_tok){.start=i,.newline=nl}; nl=0;
        if (js_digit(c)<10 || (c=='.' && js_digit(d)<10)) {
            t->kind=TNumber;
            t->number=js_number(&i);
        } else if (c=='\'' || c=='"' || c=='`' ||
                   (c=='}' && templates && braces==template_depth[templates-1])) {
            unsigned len=0, continuation=c=='}';
            if (continuation) { --templates; c='`'; }
            ++i;
            while (i<js_length && js_text[i]!=c) {
                unsigned ch=js_text[i++];
                if (ch=='\\') {
                    if (js_line(js_text[i])) {
                        if (js_text[i++]=='\r' && js_text[i]=='\n') ++i;
                        continue;
                    }
                    ch=js_escape_char(&i);
                } else if (c=='`') {
                    if (ch=='$' && js_text[i]=='{') break;
                    if (ch=='\r') { if (js_text[i]=='\n') ++i; ch='\n'; }
                } else if (ch=='\r' || ch=='\n') js_reject("newline in string");
                js_put_char(js_cooked,&len,ch);
            }
            if (i>=js_length) js_reject("unterminated string");
            if (js_text[i++]=='{') {
                if (templates==JS_DEPTH) js_reject("template nesting limit");
                template_depth[templates++]=braces;
                t->kind=continuation?TTemplateMiddle:TTemplateHead;
            } else t->kind=continuation?TTemplateTail:TString;
            t->name=js_intern(js_cooked,len);
        } else if (js_id_class(js_codepoint(i))==2 || c=='\\') {
            unsigned len=0;
            while (i<js_length) {
                unsigned ch=js_codepoint(i);
                if (ch=='\\') {
                    if (js_text[++i]!='u') js_reject("identifier escape");
                    ch=js_escape_char(&i);
                    if (js_id_class(ch)<(len?1u:2u)) js_reject("identifier character");
                } else if (!js_id_class(ch)) break;
                else i+=1+(ch>65535);
                js_put_char(js_cooked,&len,ch);
            }
            t->kind=TIdent; t->name=js_intern(js_cooked,len);
            for (unsigned k=0;k<JS_LEN(js_keywords);k++) {
                const struct js_spelling *kw=js_keywords+k;
                if (kw->length==len && js_matches(js_cooked,len,kw->text)) { t->kind=kw->token; break; }
            }
        } else {
            t->kind=TEof;
            for (unsigned k=0;k<JS_LEN(js_punctuation);k++) {
                const struct js_spelling *s=js_punctuation+k;
                if ((byte)s->text[0]!=c || s->length>js_length-i || !js_matches(js_text+i,s->length,s->text)) continue;
                if (s->token==TQuestionDot && js_digit(js_text[i+2])<10) continue;
                t->kind=s->token; i+=s->length; break;
            }
            if (t->kind==TEof) js_reject("unrecognized token");
            if (t->kind==TLBrace) ++braces;
            if (t->kind==TRBrace && braces) --braces;
        }
        t->end=i;
    }
    if (templates) js_reject("unterminated template");
    js_tokens[n]=js_tokens[n+1]=js_tokens[n+2]=(struct js_tok){.kind=TEof,.start=i,.end=i,.newline=1};
    jt=0; js_location=TOK.start;
}

// A syntactic reference is retained through assignment and method-call
// lowering. Each node carries its declaration region for lexical resolution.
enum js_kind { J_BLOCK=TEof+1, J_EXPR, J_DECL, J_BIND, J_FUNC, J_CALL, J_PROP, J_ARRAY, J_OBJECT,
               J_UNARY, J_POST, J_BINARY, J_ASSIGN, J_HOLE, J_EMPTY, J_CHAIN, J_PAIR, J_PARAM, J_SELF,
               J_RUNTIME, J_LOCAL, J_SMI, J_NULL_OBJECT, J_SPREAD, J_PROTO };
struct js_node { unsigned kind, a,b,c,d, next, scope, offset; };
struct js_scope { unsigned parent, fn, bindings; };
struct js_binding { unsigned kind, name, next, slot, init, scope, collision; };
struct js_function {
    unsigned scope, params, slots, body, arrow, name, start, end, strict, entry, index;
    const uint16_t *source;
};
static struct js_node jn[JS_NODES];
static struct js_scope jsc[JS_NODES/4];
static struct js_binding jb[JS_NODES/2];
static unsigned js_bindings[JS_NODES/2];
static struct js_function jf[JS_NODES/8];
static unsigned js_nn, js_ns, js_nb, js_nf, js_depth, js_scope;
static unsigned js_module_meta, js_dynamic_base;
static void js_enter(void) { if (++js_depth>JS_DEPTH) js_reject("nesting limit"); }
static unsigned js_node(unsigned kind, unsigned a, unsigned b, unsigned c) {
    if (++js_nn>=JS_LEN(jn)) js_reject("syntax tree limit");
    jn[js_nn]=(struct js_node){kind,a,b,c,0,0,js_scope,js_location};
    return js_nn;
}
static void js_advance(void) { ++jt; js_location=TOK.start; }
static int js_take(unsigned k) { if (TOK.kind!=k) return 0; js_advance(); return 1; }
static void js_expect(unsigned k) { if (!js_take(k)) js_reject("unexpected token"); }
static void js_semi(void) { if (!js_take(TSemi) && TOK.kind!=TRBrace && !TOK.newline) js_reject("missing statement separator"); }
static int js_ident(unsigned k) {
    return k==TIdent || k==TAs || k==TFrom || k==TOf || k==TStatic || k==TAsync || k==TUndefined;
}
static unsigned js_identifier(void) {
    if (!js_ident(TOK.kind)) js_reject("expected identifier");
    unsigned sym=TOK.name; js_advance(); return sym;
}
static unsigned js_region(unsigned fn) {
    if (++js_ns>=JS_LEN(jsc)) js_reject("scope limit");
    jsc[js_ns]=(struct js_scope){js_scope,fn,0};
    return js_scope=js_ns;
}
static unsigned js_bucket(unsigned scope, unsigned name) {
    return (scope*2654435761u+name)&(JS_LEN(js_bindings)-1);
}
static unsigned js_declare(unsigned kind, unsigned name) {
    unsigned fn=jsc[js_scope].fn, scope=kind==TVar?jf[fn].scope:js_scope;
    unsigned *bucket=js_bindings+js_bucket(scope,name);
    for (unsigned i=*bucket;i;i=jb[i].collision) if (jb[i].scope==scope && jb[i].name==name) {
        if (kind==TVar && (jb[i].kind==TVar || jb[i].kind==J_PARAM)) return i;
        js_reject("duplicate binding");
    }
    if (js_nb+1>=JS_LEN(jb)) js_reject("binding limit");
    unsigned slot=scope?jf[fn].slots++:0;
    if (slot>=8192) js_reject("function environment limit");
    ++js_nb;
    jb[js_nb]=(struct js_binding){kind,name,jsc[scope].bindings,slot,0,scope,*bucket};
    *bucket=jsc[scope].bindings=js_nb;
    return js_nb;
}
static unsigned js_expr(unsigned min);
static unsigned js_statement(void);
static unsigned js_statements(int body) {
    unsigned head=0, *tail=&head;
    int prologue=body;
    while (TOK.kind!=TEof && TOK.kind!=TRBrace) {
        unsigned s=js_statement();
        if (prologue && jn[s].kind==J_EXPR && jn[jn[s].a].kind==TString) {
            if (js_name_is(jn[jn[s].a].a,"use strict")) jf[jsc[js_scope].fn].strict=1;
        } else prologue=0;
        *tail=s; tail=&jn[s].next;
    }
    return head;
}
static unsigned js_function(unsigned start, unsigned name, int arrow, int single, int self) {
    unsigned parent=js_scope, fn=++js_nf;
    if (fn>=JS_LEN(jf)) js_reject("function limit");
    struct js_function *f=jf+fn;
    *f=(struct js_function){.slots=1,.start=start,.name=name,.arrow=arrow,.strict=jf[jsc[parent].fn].strict};
    f->scope=js_region(fn);
    if (self) js_declare(J_SELF,name);
    if (!single) js_expect(TLParen);
    while (TOK.kind!=TRParen || single) {
        unsigned binding=js_declare(J_PARAM,js_identifier());
        jb[binding].init=f->params++;
        if (single || !js_take(TComma)) break;
    }
    if (!single) js_expect(TRParen);
    if (arrow==1) {
        if (TOK.newline) js_reject("newline before arrow");
        js_expect(TArrow);
    }
    if (js_take(TLBrace)) {
        f->body=js_statements(1);
        js_expect(TRBrace);
    } else if (arrow==1) f->body=js_node(TReturn,js_expr(2),0,0);
    else js_reject("expected function body");
    f->end=js_tokens[jt-1].end;
    js_scope=parent;
    return js_node(J_FUNC,fn,0,0);
}
static int js_arrow_head(void) {
    unsigned i=jt+1;
    while (js_ident(js_tokens[i].kind)) {
        ++i;
        if (js_tokens[i].kind!=TComma) break;
        ++i;
    }
    return js_tokens[i].kind==TRParen && js_tokens[i+1].kind==TArrow;
}
static unsigned js_items(unsigned end) {
    unsigned head=0, *tail=&head, count=0, proto=0;
    while (TOK.kind!=end) {
        if (++count>8192) js_reject("argument or literal limit");
        unsigned item;
        if (end!=TRParen && js_take(TDotDotDot)) item=js_node(J_SPREAD,js_expr(2),0,0);
        else if (end==TRBrace) {
            unsigned start=TOK.start, accessor=0;
            unsigned next=js_tokens[jt+1].kind;
            if (TOK.kind==TIdent && (js_tokens[jt+1].name || next==TNumber || next==TLBracket)) {
                if (js_name_is(TOK.name,"get")) accessor=1;
                if (js_name_is(TOK.name,"set")) accessor=2;
                if (accessor) js_advance();
            }
            unsigned key=TOK.name, k=TOK.kind, computed=0, value;
            if (js_take(TLBracket)) { computed=js_expr(2); js_expect(TRBracket); key=0; }
            else if (k==TNumber) computed=js_expr(15);
            else if (key) js_advance();
            else js_reject("expected object key");
            unsigned kind=J_PAIR;
            if (accessor || TOK.kind==TLParen) {
                value=js_function(start,key,2,0,0);
                if (accessor && jf[jn[value].a].params!=accessor-1) js_reject("invalid accessor parameter count");
            } else if (js_take(TColon)) {
                if (key && js_name_is(key,"__proto__")) {
                    if (proto++) js_reject("duplicate __proto__ property");
                    kind=J_PROTO;
                }
                value=js_expr(2);
            } else if (js_ident(k)) value=js_node(TIdent,key,0,0);
            else js_reject("expected property value");
            item=js_node(kind,key,computed,value);
            jn[item].d=accessor;
        } else if (end==TRBracket && TOK.kind==TComma) item=js_node(J_HOLE,0,0,0);
        else item=js_expr(2);
        *tail=item; tail=&jn[item].next;
        if (!js_take(TComma)) break;
    }
    js_expect(end);
    return head;
}
static unsigned js_primary(void) {
    struct js_tok tok=TOK;
    if (js_ident(tok.kind) && js_tokens[jt+1].kind==TArrow) return js_function(tok.start,0,1,1,0);
    if (tok.kind==TLParen && js_arrow_head()) return js_function(tok.start,0,1,0,0);
    if (js_ident(tok.kind)) return js_node(tok.kind==TUndefined?TUndefined:TIdent,js_identifier(),0,0);
    if (tok.kind==TEof) js_reject("expected expression");
    js_advance();
    switch (tok.kind) {
    case TLParen: { unsigned e=js_expr(1); js_expect(TRParen); return e; }
    case TFunction: { unsigned name=js_ident(TOK.kind)?js_identifier():0; return js_function(tok.start,name,0,0,name!=0); }
    case TLBracket: return js_node(J_ARRAY,js_items(TRBracket),0,0);
    case TLBrace: return js_node(J_OBJECT,js_items(TRBrace),0,0);
    case TNumber: {
        // The token arena is reused when parsing the next module.
        union { double d; uint64_t bits; } value={tok.number};
        return js_node(TNumber,(unsigned)value.bits,value.bits>>32,0);
    }
    case TImport: {
        if (js_take(TDot)) {
            if (!js_module_meta || TOK.kind!=TIdent || !js_name_is(TOK.name,"meta")) js_reject("invalid import.meta");
            js_advance();
            return js_node(J_LOCAL,js_module_meta,0,0);
        }
        js_expect(TLParen);
        unsigned specifier=js_expr(2);
        js_expect(TRParen);
        jn[specifier].next=js_node(J_SMI,js_dynamic_base,0,0);
        return js_node(J_CALL,js_node(J_RUNTIME,B4_Realm,B4_DynamicImport+1,0),specifier,0);
    }
    case TTemplateHead: {
        unsigned e=js_node(TString,tok.name,0,0);
        for (;;) {
            unsigned part=js_node(J_UNARY,TTemplateHead,js_expr(1),0);
            e=js_node(J_BINARY,TPlus,e,part);
            if (TOK.kind!=TTemplateMiddle && TOK.kind!=TTemplateTail) js_reject("expected template continuation");
            e=js_node(J_BINARY,TPlus,e,js_node(TString,TOK.name,0,0));
            if (js_take(TTemplateTail)) return e;
            js_advance();
        }
    }
    case TString: case TTrue: case TFalse: case TNull: case TThis: return js_node(tok.kind,tok.name,0,0);
    case TPlus: case TMinus: case TNot: case TBitNot: case TTypeOf: case TVoid: case TDelete:
    case TPlusPlus: case TMinusMinus: return js_node(J_UNARY,tok.kind,js_expr(15),0);
    case TNew: {
        unsigned target=js_expr(17);
        unsigned args=js_take(TLParen)?js_items(TRParen):0;
        return js_node(TNew,target,args,0);
    }
    default: js_reject("unsupported expression or invalid syntax");
    }
}
static unsigned js_expr(unsigned min) {
    js_enter();
    unsigned left=js_primary(), chain=0;
    for (;;) {
        unsigned k=TOK.kind, precedence=js_ops[k].precedence;
        if (k==TDot || k==TLBracket || (min<=16 && (k==TLParen || k==TQuestionDot))) {
            unsigned optional=js_take(TQuestionDot);
            if (js_take(TLBracket)) {
                left=js_node(J_PROP,left,0,js_expr(1)); js_expect(TRBracket);
            } else if (js_take(TLParen)) left=js_node(J_CALL,left,js_items(TRParen),0);
            else {
                if (!optional) js_expect(TDot);
                if (!TOK.name || TOK.kind==TString || TOK.kind>=TTemplateHead) js_reject("expected property name");
                left=js_node(J_PROP,left,TOK.name,0); js_advance();
            }
            jn[left].d=optional;
            chain|=optional;
            continue;
        }
        if (chain) { left=js_node(J_CHAIN,left,0,0); chain=0; }
        if (min<=15 && !TOK.newline && (js_take(TPlusPlus) || js_take(TMinusMinus))) left=js_node(J_POST,k,left,0);
        else if (precedence>=min) {
            js_advance();
            left=js_node(J_BINARY,k,left,js_expr(precedence+(k!=TStarStar)));
        } else if (min<=3 && js_take(TQuestion)) {
            unsigned yes=js_expr(2); js_expect(TColon);
            left=js_node(TQuestion,left,yes,js_expr(2));
        } else if (min<=2 && (k==TAssign || js_assign_op[k])) {
            js_advance(); left=js_node(J_ASSIGN,js_assign_op[k],left,js_expr(2));
        } else if (min==1 && js_take(TComma)) left=js_node(TComma,left,js_expr(2),0);
        else break;
    }
    --js_depth;
    return left;
}
static unsigned js_declarations(void) {
    unsigned head=0,*tail=&head,kind=TOK.kind;
    js_advance();
    do {
        unsigned id=js_declare(kind,js_identifier());
        unsigned init=js_take(TAssign)?js_expr(2):0;
        if (kind==TConst && !init) js_reject("missing const initializer");
        if (jn[init].kind==J_FUNC && !jf[jn[init].a].name) jf[jn[init].a].name=jb[id].name;
        *tail=js_node(J_BIND,id,init,0); tail=&jn[*tail].next;
    } while (js_take(TComma));
    return js_node(J_DECL,head,0,0);
}
static unsigned js_parens(void) { js_expect(TLParen); unsigned e=js_expr(1); js_expect(TRParen); return e; }
static unsigned js_stmt(void) {
    unsigned k=TOK.kind, start=TOK.start, fn=jsc[js_scope].fn;
    if (js_take(TSemi)) return js_node(J_EMPTY,0,0,0);
    if (js_take(TLBrace)) {
        js_region(fn);
        unsigned block=js_node(J_BLOCK,js_statements(0),0,0);
        js_scope=jsc[js_scope].parent;
        js_expect(TRBrace); return block;
    }
    if (js_take(TFunction)) {
        unsigned name=js_identifier(), id=js_declare(js_scope==jf[fn].scope?TVar:TLet,name);
        jb[id].init=js_function(start,name,0,0,0);
        return js_node(J_EMPTY,0,0,0);
    }
    if (js_take(TIf)) {
        unsigned test=js_parens(), yes=js_statement();
        return js_node(TIf,test,yes,js_take(TElse)?js_statement():0);
    }
    if (js_take(TWhile)) { unsigned test=js_parens(); return js_node(TWhile,test,js_statement(),0); }
    if (js_take(TDo)) {
        unsigned body=js_statement(); js_expect(TWhile);
        unsigned test=js_parens(); js_semi(); return js_node(TDo,test,body,0);
    }
    if (js_take(TFor)) {
        js_expect(TLParen); js_region(fn);
        unsigned init=0;
        if (TOK.kind==TConst || TOK.kind==TLet || TOK.kind==TVar) init=js_declarations();
        else if (TOK.kind!=TSemi) init=js_node(J_EXPR,js_expr(1),0,0);
        js_expect(TSemi);
        unsigned test=TOK.kind==TSemi?0:js_expr(1); js_expect(TSemi);
        unsigned step=TOK.kind==TRParen?0:js_expr(1); js_expect(TRParen);
        unsigned node=js_node(TFor,init,test,step);
        jn[node].d=js_statement(); js_scope=jsc[js_scope].parent; return node;
    }
    if (js_take(TTry)) {
        if (TOK.kind!=TLBrace) js_reject("expected try block");
        unsigned body=js_statement(); js_expect(TCatch); js_region(fn);
        unsigned id=0;
        if (js_take(TLParen)) { id=js_declare(TLet,js_identifier()); js_expect(TRParen); }
        if (TOK.kind!=TLBrace) js_reject("expected catch block");
        unsigned handler=js_statement(); js_scope=jsc[js_scope].parent;
        if (TOK.kind==TFinally) js_reject("finally not supported");
        return js_node(TTry,body,id,handler);
    }
    unsigned s;
    if (js_take(TReturn) || js_take(TThrow)) {
        if (k==TReturn && (!fn || jf[fn].arrow==3)) js_reject("return outside function");
        if (k==TThrow && TOK.newline) js_reject("newline after throw");
        unsigned value=k==TReturn && (TOK.newline || TOK.kind==TRBrace || TOK.kind==TSemi)?0:js_expr(1);
        s=js_node(k,value,0,0);
    } else if (js_take(TBreak) || js_take(TContinue)) s=js_node(k,0,0,0);
    else if (k==TVar || k==TLet || k==TConst) s=js_declarations();
    else s=js_node(J_EXPR,js_expr(1),0,0);
    js_semi(); return s;
}
static unsigned js_statement(void) { js_enter(); unsigned s=js_stmt(); --js_depth; return s; }
static void js_reset(void) {
    for (unsigned i=1;i<=js_nb;i++) js_bindings[js_bucket(jb[i].scope,jb[i].name)]=0;
    js_nn=js_ns=js_nb=js_nf=js_scope=js_depth=0;
    js_dynamic_base=js_module_meta=0;
    jf[0]=(struct js_function){0}; jsc[0]=(struct js_scope){0};
}
static void js_save_source(unsigned first) {
    if (first>js_nf) return;
    uint16_t *source=js_permanent(2*js_length);
    copy((byte *)source,(const byte *)js_text,2*js_length);
    for (unsigned i=first;i<=js_nf;i++) jf[i].source=source;
}
static void js_parse(const byte *src, long size) {
    js_reset();
    if (import_base>0) js_dynamic_base=js_utf8_name(lookup(import_base)->data,length(import_base));
    js_lex(src,size);
    jf[0].body=js_statements(1);
    if (TOK.kind!=TEof) js_reject("unexpected closing brace");
    js_save_source(1);
}
