// BrowserDomBridge's consuming module-graph provider. Resolution and fetch
// precede begin_script; compilation and evaluation happen on the VM stack.
// Handles and cache entries never contain unrooted pointers into the JS heap.
#pragma once
#define JS_MODULE_BINDINGS \
    HOST("take_resolved_modules",js_take_resolved), \
    HOST("execute_module_script_resolve",js_static_graph), \
    HOST("execute_module_script_compile",js_compile_graph), \
    HOST("execute_module_script_begin",begin_script), HOST("execute_module_script_end",end_script), \
    HOST("execute_dynamic_module_script_resolve",js_dynamic_graph), \
    HOST("execute_dynamic_module_script_compile",js_compile_graph), \
    HOST("execute_dynamic_module_script_begin",begin_script), HOST("execute_dynamic_module_script_end",end_script)

// ImportMap.serialize transmits normalized absolute addresses, scoped keys
// and blocked (null) entries. Reuse the lexer for its JSON string escaping.
struct js_mapping { unsigned scope, key, value; };
static struct js_mapping js_maps[4096];
static unsigned js_map_count;
static unsigned js_string_token(void) {
    unsigned name=TOK.name; js_expect(TString); return name;
}
static void js_parse_mappings(unsigned scope) {
    js_expect(TLBrace);
    while (TOK.kind!=TRBrace) {
        unsigned key=js_string_token(); js_expect(TColon);
        unsigned value=js_take(TNull)?0:js_string_token();
        if (js_map_count==JS_LEN(js_maps)) js_reject("import map limit");
        js_maps[js_map_count++]=(struct js_mapping){scope,key,value};
        if (!js_take(TComma)) break;
    }
    js_expect(TRBrace);
}
static void js_import_map(const byte *src, unsigned size) {
    js_map_count=0;
    if (!size) return;
    js_lex(src,size); js_expect(TLBrace);
    while (TOK.kind!=TRBrace) {
        unsigned section=js_string_token(); js_expect(TColon);
        if (js_name_is(section,"imports")) js_parse_mappings(0);
        else if (js_name_is(section,"scopes")) {
            js_expect(TLBrace);
            while (TOK.kind!=TRBrace) {
                unsigned scope=js_string_token(); js_expect(TColon); js_parse_mappings(scope);
                if (!js_take(TComma)) break;
            }
            js_expect(TRBrace);
        } else if (js_name_is(section,"integrity")) {
            js_expect(TLBrace);
            if (!js_take(TRBrace)) js_reject("module integrity metadata not supported");
        } else js_reject("unknown import map section");
        if (!js_take(TComma)) break;
    }
    js_expect(TRBrace); js_expect(TEof);
}
static unsigned js_url_text(unsigned name, char out[HTTP_URL_MAX]) {
    long chain=from_string((const byte *)(B4_Heap+JS_NAMES[name].bits));
    if (chain<0) js_reject("invalid module URL");
    unsigned n=length(chain);
    if (n && n<HTTP_URL_MAX) copy((byte *)out,lookup(chain)->data,n);
    release(chain);
    if (n>=HTTP_URL_MAX) js_reject("module URL too long");
    out[n]=0;
    if ((unsigned)text_length(out)!=n) js_reject("NUL in module URL");
    return n;
}
static int js_prefix_match(const char *key, const char *text) {
    unsigned i=0;
    while (key[i] && text[i]==key[i]) ++i;
    return !key[i] && (!text[i] || (i && key[i-1]=='/'));
}
static byte js_records[JS_INPUT];
static unsigned js_records_size;
static void js_record_text(const char *s) {
    unsigned n=text_length(s);
    if (n>sizeof js_records-js_records_size-1) js_reject("resolved module record limit");
    copy(js_records+js_records_size,(const byte *)s,n);
    js_records_size+=n;
}
static void js_record_string(const char *s) {
    js_record_text("\"");
    while (*s) {
        byte c=*s++;
        if (c<32) js_reject("control character in module specifier");
        if (c=='"' || c=='\\') js_record_text("\\");
        if (js_records_size>=sizeof js_records-1) js_reject("resolved module record limit");
        js_records[js_records_size++]=c;
    }
    js_record_text("\"");
}
static long js_take_resolved(void) {
    if (!js_records_size) return 0;
    long id=begin();
    append(lookup(id),js_records,js_records_size); put_byte(id,']');
    js_records_size=0;
    return commit(id);
}
static unsigned js_resolve_url(unsigned base_id, unsigned spec_id) {
    char base[HTTP_URL_MAX],spec[HTTP_URL_MAX],normalized[HTTP_URL_MAX],key[HTTP_URL_MAX],addr[HTTP_URL_MAX],resolved[HTTP_URL_MAX];
    js_url_text(base_id,base); js_url_text(spec_id,spec);
    int data=resource_prefix(spec,"data:");
    int url=spec[0]=='/' || resource_prefix(spec,"./") || resource_prefix(spec,"../") ||
            resource_prefix(spec,"http:") || resource_prefix(spec,"https:");
    if (url && http_resolve(base,spec,normalized)) js_reject("invalid module URL");
    const char *name=url?normalized:spec;
    int best=-1, best_scope=-1, best_key=-1;
    for (unsigned i=0;i<js_map_count;i++) {
        struct js_mapping *entry=js_maps+i;
        int scope=0;
        if (entry->scope) {
            scope=js_url_text(entry->scope,key);
            if (!js_prefix_match(key,base)) continue;
        }
        int n=js_url_text(entry->key,key);
        if (scope<best_scope || (scope==best_scope && n<=best_key) || !js_prefix_match(key,name)) continue;
        if (data && name[n]) continue; // Only exact remaps for non-special URLs.
        best_scope=scope; best_key=n; best=i;
    }
    const char *result=name;
    if (best>=0) {
        if (!js_maps[best].value) js_reject("blocked module specifier");
        js_url_text(js_maps[best].value,addr); result=addr;
        if (name[best_key]) {
            if (http_resolve(addr,name+best_key,resolved) || !js_prefix_match(addr,resolved)) js_reject("module escapes import map prefix");
            result=resolved;
        }
    } else if (!url && !data) js_reject("bare module specifier is not mapped");
    js_record_text(js_records_size?",[":"[["); js_record_string(base); js_record_text(","); js_record_string(name);
    js_record_text(url?",true]":data?",false]":",null]");
    return js_utf8_name((const byte *)result,text_length(result));
}

// A document's first successful fetch owns the source for a given URL.
// The JS realm's EvaluateModule intrinsic, not this cache, owns evaluation,
// exceptions, frozen namespaces, and exactly-once side effects.
struct js_source { unsigned url, base, start, size; };
static struct js_source js_sources[512];
static byte js_source_bytes[8u<<20];
static unsigned js_source_count, js_source_used;
static int js_mime(const char *s) {
    const char *types[]={"text/javascript","application/javascript","application/ecmascript","text/ecmascript","application/x-javascript"};
    for (unsigned i=0;i<JS_LEN(types);i++) {
        if (resource_prefix(s,types[i])) {
            char c=s[text_length(types[i])];
            if (!c || c==';' || c==' ') return 1;
        }
    }
    return 0;
}
static struct js_source js_get_source(unsigned url,const byte *initial,unsigned size) {
    for (unsigned i=0;i<js_source_count;i++) if (js_sources[i].url==url) return js_sources[i];
    unsigned room=sizeof js_source_bytes-js_source_used;
    if (js_source_count==JS_LEN(js_sources) || !room) js_reject("document module cache limit");
    byte *out=js_source_bytes+js_source_used;
    unsigned base=url;
    if (initial) {
        if (size>room) js_reject("document module source limit");
        copy(out,initial,size);
    } else {
        char address[HTTP_URL_MAX]; struct http_response response;
        js_url_text(url,address);
        if (!resource_fetch(address,HTTP_CORS,out,room<JS_INPUT?room:JS_INPUT,&response)) js_reject("module fetch failed");
        if (!js_mime(response.type)) js_reject("non-JavaScript module response");
        if (response.url[0]) base=js_utf8_name((const byte *)response.url,text_length(response.url));
        size=response.size;
    }
    struct js_source source={url,base,js_source_used,size};
    js_source_used+=size;
    js_sources[js_source_count++]=source;
    return source;
}

// ModuleLoader.ResolvedModule equivalents. Edges refer to indices, never to
// heap addresses. Every module gets a strict function scope and an outer
// graph-local slot containing its live namespace object.
struct js_module { unsigned url, base, cached, fn, ns, meta, first, last, exports, visited; };
struct js_edge { unsigned target,next,star; };
struct js_export { unsigned name, local, edge, next, star, ambiguous; };
struct js_import { unsigned binding, name, edge; };
static struct js_module jm[257];
static struct js_edge je[4096];
static struct js_export jx[16384];
static struct js_import ji[8192];
static unsigned jm_count, je_count, jx_count, ji_count, jm_root, jm_default;
static unsigned js_module_add(unsigned url,unsigned base,unsigned cached) {
    for (unsigned i=1;i<=jm_count;i++) if (jm[i].url==url && jm[i].cached) return i;
    if (++jm_count>=JS_LEN(jm)) js_reject("module graph size limit");
    unsigned saved=js_scope; js_scope=jm_root;
    unsigned id=js_declare(TLet,0x80000000u+jm_count);
    js_scope=saved;
    jm[jm_count]=(struct js_module){.url=url,.base=base,.cached=cached,.ns=id};
    return jm_count;
}
static unsigned js_module_edge(struct js_module *m, int star) {
    if (++je_count>=JS_LEN(je)) js_reject("module dependency limit");
    unsigned url=js_resolve_url(m->base,js_string_token());
    je[je_count]=(struct js_edge){js_module_add(url,url,1),0,star};
    if (m->last) je[m->last].next=je_count; else m->first=je_count;
    m->last=je_count;
    return je_count;
}
static unsigned js_exported(struct js_module *m,unsigned name) {
    for (unsigned i=m->exports;i;i=jx[i].next) if (jx[i].name==name) return i;
    return 0;
}
static unsigned js_export_add(struct js_module *m,unsigned name,unsigned local,unsigned edge) {
    if (js_exported(m,name)) js_reject("duplicate module export");
    if (++jx_count>=JS_LEN(jx)) js_reject("module export limit");
    jx[jx_count]=(struct js_export){name,local,edge,m->exports,0,0};
    return m->exports=jx_count;
}
static unsigned js_module_name(void) {
    if (!TOK.name || TOK.kind>=TTemplateHead) js_reject("expected import or export name");
    unsigned name=TOK.name; js_advance(); return name;
}
static void js_import_add(unsigned name, unsigned local) {
    if (++ji_count>=JS_LEN(ji)) js_reject("module import limit");
    ji[ji_count]=(struct js_import){js_declare(TImport,local),name,0};
}
static void js_import_clause(struct js_module *m) {
    js_expect(TImport);
    if (TOK.kind==TString) { js_module_edge(m,0); js_semi(); return; }
    unsigned first=ji_count+1;
    int another=1;
    if (js_ident(TOK.kind)) { js_import_add(jm_default,js_identifier()); another=js_take(TComma); }
    if (another && js_take(TStar)) { js_expect(TAs); js_import_add(0,js_identifier()); }
    else if (another) {
        js_expect(TLBrace);
        while (TOK.kind!=TRBrace) {
            int identifier=js_ident(TOK.kind);
            unsigned name=js_module_name();
            if (!identifier && TOK.kind!=TAs) js_reject("import requires a local identifier");
            js_import_add(name,js_take(TAs)?js_identifier():name);
            if (!js_take(TComma)) break;
        }
        js_expect(TRBrace);
    }
    js_expect(TFrom);
    unsigned edge=js_module_edge(m,0);
    for (unsigned i=first;i<=ji_count;i++) ji[i].edge=edge;
    js_semi();
}
static unsigned js_init_binding(unsigned id,unsigned value) {
    return js_node(J_DECL,js_node(J_BIND,id,value,0),0,0);
}
static unsigned js_export_clause(struct js_module *m) {
    js_expect(TExport);
    if (js_take(TStar)) {
        unsigned name=js_take(TAs)?js_module_name():0;
        js_expect(TFrom); unsigned edge=js_module_edge(m,!name);
        if (name) js_export_add(m,name,0,edge);
        js_semi(); return 0;
    }
    if (js_take(TLBrace)) {
        unsigned first=jx_count+1;
        while (TOK.kind!=TRBrace) {
            unsigned local=js_module_name();
            js_export_add(m,js_take(TAs)?js_module_name():local,local,0);
            if (!js_take(TComma)) break;
        }
        js_expect(TRBrace);
        if (js_take(TFrom)) {
            unsigned edge=js_module_edge(m,0);
            for (unsigned i=first;i<=jx_count;i++) jx[i].edge=edge;
        }
        js_semi(); return 0;
    }
    int def=js_take(TDefault);
    if (TOK.kind==TFunction) {
        unsigned start=TOK.start; js_advance();
        unsigned name=def && TOK.kind==TLParen?jm_default:js_identifier();
        unsigned id=js_declare(TVar,name);
        jb[id].init=js_function(start,name,0,0,0);
        js_export_add(m,def?jm_default:name,name,0);
        return 0;
    }
    if (def) {
        unsigned id=js_declare(TConst,jm_default), value=js_expr(2);
        js_export_add(m,jm_default,jm_default,0); js_semi();
        return js_init_binding(id,value);
    }
    if (TOK.kind!=TConst && TOK.kind!=TLet && TOK.kind!=TVar) js_reject("unsupported export declaration");
    unsigned decl=js_declarations();
    for (unsigned i=jn[decl].a;i;i=jn[i].next) {
        unsigned name=jb[jn[i].a].name;
        js_export_add(m,name,name,0);
    }
    js_semi(); return decl;
}
static unsigned js_synthetic_function(void) {
    if (++js_nf>=JS_LEN(jf)) js_reject("module function limit");
    jf[js_nf]=(struct js_function){.slots=1,.arrow=3,.strict=1,.scope=js_region(js_nf)};
    return js_nf;
}
static void js_module_parse(struct js_module *m,const byte *source,unsigned size) {
    if (m->cached) {
        struct js_source cached=js_get_source(m->url,source,size);
        m->base=cached.base; source=js_source_bytes+cached.start; size=cached.size;
    }
    js_lex(source,size);
    js_scope=jm_root; js_dynamic_base=m->base;
    m->fn=js_synthetic_function();
    m->meta=js_module_meta=js_declare(TConst,0x80000000u);
    unsigned *tail=&jf[m->fn].body;
    while (TOK.kind!=TEof) {
        if (TOK.kind==TImport && js_tokens[jt+1].kind!=TLParen && js_tokens[jt+1].kind!=TDot) {
            js_import_clause(m); continue;
        }
        unsigned stmt=TOK.kind==TExport?js_export_clause(m):js_statement();
        if (stmt) { *tail=stmt; tail=&jn[stmt].next; }
    }
    js_save_source(m->fn+1);
}
static unsigned js_dependency_value(unsigned edge,unsigned name) {
    struct js_module *dep=jm+je[edge].target;
    unsigned ns=js_node(J_LOCAL,dep->ns,0,0);
    if (!name) return ns;
    unsigned ex=js_exported(dep,name);
    if (!ex || jx[ex].ambiguous) js_reject("missing or ambiguous module export");
    return js_node(J_PROP,ns,name,0);
}
static void js_link_exports(void) {
    int changed;
    do {
        changed=0;
        for (unsigned i=1;i<=jm_count;i++) for (unsigned e=jm[i].first;e;e=je[e].next) {
            if (!je[e].star) continue;
            for (unsigned j=jm[je[e].target].exports;j;j=jx[j].next) {
                unsigned name=jx[j].name;
                if (name==jm_default) continue;
                unsigned k=js_exported(jm+i,name);
                if (!k) {
                    k=js_export_add(jm+i,name,name,e);
                    jx[k].star=1; changed=1;
                }
                if (jx[k].star && !jx[k].ambiguous && (jx[j].ambiguous || je[jx[k].edge].target!=je[e].target)) {
                    jx[k].ambiguous=1; changed=1;
                }
            }
        }
    } while (changed);
    for (unsigned i=1;i<=ji_count;i++) jb[ji[i].binding].init=js_dependency_value(ji[i].edge,ji[i].name);
}
static unsigned js_evaluate_module(struct js_module *m) {
    // buildDirectBaselineModuleProgram: namespace properties are getters,
    // never copies of the value at the time the dependency finished.
    struct js_function *f=jf+m->fn;
    unsigned pairs=0;
    for (unsigned i=m->exports;i;i=jx[i].next) {
        struct js_export *ex=jx+i;
        if (ex->ambiguous) continue;
        js_scope=f->scope;
        unsigned getter=js_synthetic_function(), value;
        if (ex->edge) value=js_dependency_value(ex->edge,ex->local);
        else {
            unsigned local=js_binding(f->scope,ex->local);
            if (!local || jb[local].scope!=f->scope) js_reject("export of undeclared binding");
            value=js_node(J_LOCAL,local,0,0);
        }
        jf[getter].body=js_node(TReturn,value,0,0);
        js_scope=f->scope;
        unsigned pair=js_node(J_PAIR,ex->name,0,js_node(J_FUNC,getter,0,0));
        jn[pair].d=1; jn[pair].next=pairs; pairs=pair;
    }
    js_scope=f->scope;
    unsigned url=js_utf8_name((const byte *)"url",3);
    unsigned meta_pair=js_node(J_PAIR,url,0,js_node(TString,m->base,0,0));
    unsigned meta=js_init_binding(m->meta,js_node(J_NULL_OBJECT,meta_pair,0,0));
    unsigned ns=js_init_binding(m->ns,js_node(J_NULL_OBJECT,pairs,0,0));
    jn[meta].next=ns; jn[ns].next=f->body; f->body=meta;
    unsigned *tail=&jn[ns].next;
    while (*tail) tail=&jn[*tail].next;
    *tail=js_node(TReturn,js_node(J_LOCAL,m->ns,0,0),0,0);
    js_scope=jm_root;
    unsigned key=m->cached?js_node(TString,m->url,0,0):js_node(TUndefined,0,0,0);
    jn[key].next=js_node(J_FUNC,m->fn,0,0);
    unsigned intrinsic=js_node(J_RUNTIME,B4_Realm,B4_EvaluateModule+1,0);
    return js_init_binding(m->ns,js_node(J_CALL,intrinsic,key,0));
}
static void js_graph_program(void) {
    js_link_exports();
    // Dependency-first order; a back edge shares its graph slot.
    unsigned stack[JS_LEN(jm)], edges[JS_LEN(jm)], n=1;
    stack[0]=1; edges[0]=jm[1].first; jm[1].visited=1;
    unsigned *tail=&jf[0].body;
    while (n) {
        unsigned e=edges[n-1];
        if (!e) {
            unsigned stmt=js_evaluate_module(jm+stack[--n]);
            *tail=stmt; tail=&jn[stmt].next;
        } else {
            edges[n-1]=je[e].next;
            unsigned dep=je[e].target;
            if (jm[dep].visited) continue;
            jm[dep].visited=1; stack[n]=dep; edges[n++]=jm[dep].first;
        }
    }
    *tail=js_node(J_EXPR,js_node(J_LOCAL,jm[1].ns,0,0),0,0);
}

// Keep the compiled graph as well as the module source. Repeated imports
// must not consume more sealed code pages or function table slots. Like
// BrowserDomBridge, key inline entries by their source, not URL alone.
struct js_graph_key { unsigned url,base,map,inline_text; long entry; };
static struct js_graph_key js_graph_cache[1024];
static unsigned js_graph_count;
// One pending graph: registerCurrentStackScriptEntry invokes resolve, begin,
// compile in sequence, with no JS callback between resolution and publication.
static struct {
    struct js_checkpoint saved;
    struct js_graph_key graph;
    long token;
    unsigned bytes,sources,records;
} js_pending;
static void js_graph_rollback(void) {
    js_rollback(js_pending.saved);
    js_source_used=js_pending.bytes; js_source_count=js_pending.sources;
    js_records_size=js_pending.records; js_pending.token=0;
}
static void js_graph_request(struct chain *request, int dynamic) {
    const byte *data=request->data;
    unsigned at=0, starts[3], sizes[3];
    for (unsigned i=0;i<3;i++) {
        starts[i]=at;
        while (at<request->size && data[at]!='\n') ++at;
        if (at>=request->size) js_reject("malformed module request");
        sizes[i]=at-starts[i]; ++at;
    }
    unsigned map=dynamic?1:2;
    js_import_map(data+starts[map],sizes[map]);
    jm_count=je_count=jx_count=ji_count=0;
    jm_root=jf[0].scope=js_region(0); jf[0].strict=1;
    jm_default=js_utf8_name((const byte *)"default",7);
    unsigned url=js_utf8_name(data,sizes[0]);
    unsigned base,cached;
    const byte *initial=0;
    unsigned size=0;
    if (dynamic) {
        unsigned source=0;
        for (unsigned i=0;i<sizes[2];i++) {
            unsigned d=data[starts[2]+i]-'0';
            if (d>9 || source>=4194304) js_reject("invalid module source ID");
            source=10*source+d;
        }
        if (source>=JS_CELL(B4_NameCount)) js_reject("unknown module source ID");
        unsigned spec=js_utf8_name(data+at,request->size-at);
        url=js_resolve_url(source?source:url,spec);
        base=url; cached=1;
    } else {
        base=js_utf8_name(data+starts[1],sizes[1]);
        if (at>=request->size || (data[at]!='0' && data[at]!='1')) js_reject("invalid module identity");
        cached=data[at++]=='1';
        initial=data+at; size=request->size-at;
    }
    js_pending.graph=(struct js_graph_key){0};
    if (cached || size<=8192) {
        unsigned map_id=js_utf8_name(data+starts[map],sizes[map]);
        unsigned text=cached?0:js_utf8_name(initial,size);
        for (unsigned i=0;i<js_graph_count;i++) {
            struct js_graph_key *g=js_graph_cache+i;
            if (g->url==url && g->base==base && g->map==map_id && g->inline_text==text) {
                js_pending.graph=*g;
                return;
            }
        }
        js_pending.graph=(struct js_graph_key){url,base,map_id,text,0};
    }
    js_module_add(url,base,cached);
    js_module_parse(jm+1,initial,size);
    for (unsigned i=2;i<=jm_count;i++) js_module_parse(jm+i,0,0);
    js_graph_program();
}
static long js_resolve_graph(long id, int dynamic) {
    if (id<=0) return 0;
    js_pending.saved=js_checkpoint(); js_pending.token=id;
    js_pending.bytes=js_source_used; js_pending.sources=js_source_count; js_pending.records=js_records_size;
    if (__builtin_setjmp(js_escape)) { js_graph_rollback(); release(id); return 0; }
    js_reset();
    js_graph_request(lookup(id),dynamic);
    release(id);
    return id+1;
}
static long js_static_graph(long id) { return js_resolve_graph(id,0); }
static long js_dynamic_graph(long id) { return js_resolve_graph(id,1); }
static long js_compile_graph(long token) {
    if (!token || js_pending.token!=token) return 0;
    if (__builtin_setjmp(js_escape)) { js_graph_rollback(); return 0; }
    if (!js_pending.graph.entry) {
        js_pending.graph.entry=js_publish();
        if (js_pending.graph.url && js_graph_count<JS_LEN(js_graph_cache))
            js_graph_cache[js_graph_count++]=js_pending.graph;
    }
    js_pending.token=0;
    return js_pending.graph.entry;
}
