/*
 * brwc: offline Gen12 compute-kernel compiler built on Mesa's brw backend.
 *
 * SPIR-V (GLSL compute, via glslangValidator) -> spirv_to_nir -> the anv-like
 * NIR lowering sequence -> brw_compile_cs for a chosen Intel device (default
 * ADL-S 8086:4680). Emits the raw kernel binary plus a small JSON sidecar
 * describing how to dispatch it (SIMD variant offsets, push-constant layout,
 * binding-table layout, SLM/scratch sizes). This is the oracle corpus
 * generator for src/Intel (decoder/disassembler/emulator); it is built
 * against a Mesa build tree by tools/intel/build_brwc.sh.
 *
 * Resource model (what the sidecar promises the dispatcher):
 *   - push constants (Vulkan push_constant block) occupy push bytes
 *     [0, user_push_bytes), padded to 32 bytes; on Gfx12.0 the subgroup id
 *     dword follows in its own register (the per-thread payload).
 *   - SSBO (set 0, binding N) -> binding table index N, accessed through
 *     stateful dataport messages.
 *   - buffer_reference pointers -> A64 stateless messages.
 *   - shared memory -> SLM.
 */

#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#include "compiler/nir/nir.h"
#include "compiler/nir/nir_builder.h"
#include "compiler/spirv/nir_spirv.h"
#include "compiler/brw/brw_compiler.h"
#include "compiler/brw/brw_nir.h"
#include "dev/intel_device_info.h"
#include "dev/intel_debug.h"
#include "util/ralloc.h"

static std::vector<uint32_t>
read_words(const char *path)
{
   FILE *f = fopen(path, "rb");
   if (!f) { perror(path); exit(1); }
   std::vector<uint32_t> w;
   uint32_t x;
   while (fread(&x, 4, 1, f) == 1) w.push_back(x);
   fclose(f);
   return w;
}

/* vulkan_resource_index(set, binding) -> vec2(binding, 0);
 * load_vulkan_descriptor(x) -> x. */
static bool
lower_descriptors_instr(nir_builder *b, nir_intrinsic_instr *intrin, void *)
{
   switch (intrin->intrinsic) {
   case nir_intrinsic_vulkan_resource_index: {
      b->cursor = nir_before_instr(&intrin->instr);
      unsigned binding = nir_intrinsic_binding(intrin);
      nir_def *idx = nir_iadd_imm(b, intrin->src[0].ssa, binding);
      nir_def_replace(&intrin->def, nir_vec2(b, idx, nir_imm_int(b, 0)));
      return true;
   }
   case nir_intrinsic_vulkan_resource_reindex: {
      b->cursor = nir_before_instr(&intrin->instr);
      nir_def *base = intrin->src[0].ssa;
      nir_def *idx = nir_iadd(b, nir_channel(b, base, 0), intrin->src[1].ssa);
      nir_def_replace(&intrin->def, nir_vec2(b, idx, nir_channel(b, base, 1)));
      return true;
   }
   case nir_intrinsic_load_vulkan_descriptor: {
      nir_def_replace(&intrin->def, intrin->src[0].ssa);
      return true;
   }
   default:
      return false;
   }
}

/* No vkCmdDispatchBase support: base workgroup id is always zero. */
static bool
lower_base_workgroup_id(nir_builder *b, nir_intrinsic_instr *intrin, void *)
{
   if (intrin->intrinsic != nir_intrinsic_load_base_workgroup_id)
      return false;
   b->cursor = nir_instr_remove(&intrin->instr);
   nir_def_rewrite_uses(&intrin->def, nir_imm_zero(b, 3, 32));
   return true;
}

/* image_deref_* on a (set 0, binding N) image -> image_* with index N
 * (binding table index N, like the SSBO mapping). */
static bool
lower_image_derefs_instr(nir_builder *b, nir_intrinsic_instr *intrin, void *)
{
   switch (intrin->intrinsic) {
   case nir_intrinsic_image_deref_load:
   case nir_intrinsic_image_deref_store:
   case nir_intrinsic_image_deref_atomic:
   case nir_intrinsic_image_deref_atomic_swap:
   case nir_intrinsic_image_deref_size:
   case nir_intrinsic_image_deref_samples:
   case nir_intrinsic_image_deref_load_param_intel:
      break;
   default:
      return false;
   }
   nir_deref_instr *deref = nir_src_as_deref(intrin->src[0]);
   nir_variable *var = nir_deref_instr_get_variable(deref);
   b->cursor = nir_before_instr(&intrin->instr);
   nir_rewrite_image_intrinsic(intrin, nir_imm_int(b, var->data.binding), nir_image_intrinsic_type_default);
   return true;
}

struct push_state { unsigned user_bytes; };

static bool
lower_push_instr(nir_builder *b, nir_intrinsic_instr *intrin, void *)
{
   if (intrin->intrinsic != nir_intrinsic_load_push_constant)
      return false;
   b->cursor = nir_before_instr(&intrin->instr);
   nir_def *data = nir_load_push_data_intel(
      b, intrin->def.num_components, intrin->def.bit_size,
      intrin->src[0].ssa,
      .base = nir_intrinsic_base(intrin),
      .range = nir_intrinsic_range(intrin));
   nir_def_replace(&intrin->def, data);
   return true;
}

static void
shared_type_info(const struct glsl_type *type, unsigned *size, unsigned *align)
{
   assert(glsl_type_is_vector_or_scalar(type));
   uint32_t comp_size = glsl_type_is_boolean(type) ? 4 : glsl_get_bit_size(type) / 8;
   unsigned length = glsl_get_vector_elements(type);
   *size = comp_size * length;
   *align = comp_size * (length == 3 ? 4 : length);
}

static void
log_cb(void *, unsigned *, const char *fmt, ...)
{
   if (!getenv("BRWC_LOG")) return;
   va_list ap;
   va_start(ap, fmt);
   vfprintf(stderr, fmt, ap);
   va_end(ap);
}

int
main(int argc, char **argv)
{
   int pci_id = 0x4680;
   int required_simd = 0;
   const char *in = NULL, *out = NULL;
   for (int i = 1; i < argc; i++) {
      if (!strcmp(argv[i], "--pci") && i + 1 < argc) pci_id = strtol(argv[++i], NULL, 0);
      else if (!strcmp(argv[i], "--simd") && i + 1 < argc) required_simd = atoi(argv[++i]);
      else if (!in) in = argv[i];
      else out = argv[i];
   }
   if (!in || !out) {
      fprintf(stderr, "usage: brwc [--pci 0x4680] [--simd 8|16|32] in.spv out_prefix\n");
      return 2;
   }

   struct intel_device_info devinfo;
   if (!intel_get_device_info_from_pci_id(pci_id, &devinfo)) {
      fprintf(stderr, "unknown pci id 0x%x\n", pci_id);
      return 1;
   }

   process_intel_debug_variable();
   void *mem = ralloc_context(NULL);
   glsl_type_singleton_init_or_ref();
   struct brw_compiler *compiler = brw_compiler_create(mem, &devinfo);
   compiler->shader_debug_log = log_cb;
   compiler->shader_perf_log = log_cb;

   std::vector<uint32_t> words = read_words(in);

   struct spirv_to_nir_options spirv_opts = {};
   spirv_opts.environment = NIR_SPIRV_VULKAN;
   spirv_opts.ubo_addr_format = nir_address_format_32bit_index_offset;
   spirv_opts.ssbo_addr_format = nir_address_format_32bit_index_offset;
   spirv_opts.phys_ssbo_addr_format = nir_address_format_64bit_global;
   spirv_opts.push_const_addr_format = nir_address_format_logical;
   spirv_opts.shared_addr_format = nir_address_format_32bit_offset;
   spirv_opts.min_ubo_alignment = 64;
   spirv_opts.min_ssbo_alignment = 4;

   const nir_shader_compiler_options *nir_opts =
      &compiler->nir_options[MESA_SHADER_COMPUTE];
   nir_shader *nir = spirv_to_nir(words.data(), words.size(), NULL,
                                  MESA_SHADER_COMPUTE, "main", &spirv_opts,
                                  nir_opts);
   if (!nir) { fprintf(stderr, "spirv_to_nir failed\n"); return 1; }
   ralloc_steal(mem, nir);

   /* vk_spirv_to_nir-like cleanup */
   NIR_PASS(_, nir, nir_lower_variable_initializers, nir_var_function_temp);
   NIR_PASS(_, nir, nir_lower_returns);
   NIR_PASS(_, nir, nir_inline_functions);
   NIR_PASS(_, nir, nir_opt_copy_prop);
   NIR_PASS(_, nir, nir_opt_deref);
   nir_remove_non_entrypoints(nir);
   NIR_PASS(_, nir, nir_lower_variable_initializers, ~nir_var_function_temp);
   NIR_PASS(_, nir, nir_split_var_copies);
   NIR_PASS(_, nir, nir_split_per_member_structs);
   NIR_PASS(_, nir, nir_remove_dead_variables,
            (nir_variable_mode)(nir_var_shader_in | nir_var_shader_out |
                                nir_var_system_value | nir_var_mem_shared),
            NULL);
   NIR_PASS(_, nir, nir_propagate_invariant, false);
   NIR_PASS(_, nir, nir_lower_global_vars_to_local);
   NIR_PASS(_, nir, nir_lower_vars_to_ssa);

   /* anv_shader_preprocess_nir */
   const nir_opt_access_options opt_access_options = { .is_vulkan = true };
   NIR_PASS(_, nir, nir_opt_access, &opt_access_options);
   struct brw_nir_compiler_opts opts = {};
   brw_preprocess_nir(compiler, nir, &opts);
   NIR_PASS(_, nir, nir_opt_barrier_modes);
   NIR_PASS(_, nir, nir_opt_acquire_release_barriers, SCOPE_QUEUE_FAMILY);
   nir_shader_gather_info(nir, nir_shader_get_entrypoint(nir));

   if (required_simd)
      nir->info.min_subgroup_size = nir->info.max_subgroup_size = required_simd;

   /* anv_shader_lower_nir (compute subset) */
   NIR_PASS(_, nir, nir_lower_memory_model);
   NIR_PASS(_, nir, nir_lower_explicit_io, nir_var_mem_push_const,
            nir_address_format_32bit_offset);
   NIR_PASS(_, nir, nir_lower_explicit_io, nir_var_mem_global,
            nir_address_format_64bit_global);
   NIR_PASS(_, nir, nir_shader_intrinsics_pass, lower_descriptors_instr,
            nir_metadata_control_flow, NULL);
   NIR_PASS(_, nir, nir_shader_intrinsics_pass, lower_image_derefs_instr,
            nir_metadata_control_flow, NULL);
   NIR_PASS(_, nir, nir_lower_explicit_io, nir_var_mem_ubo,
            nir_address_format_32bit_index_offset);
   NIR_PASS(_, nir, nir_lower_explicit_io, nir_var_mem_ssbo,
            nir_address_format_32bit_index_offset);
   NIR_PASS(_, nir, nir_lower_vars_to_ssa);
   NIR_PASS(_, nir, nir_remove_dead_variables, nir_var_function_temp, NULL);
   NIR_PASS(_, nir, nir_opt_copy_prop);
   NIR_PASS(_, nir, nir_opt_constant_folding);
   NIR_PASS(_, nir, nir_opt_dce);
   NIR_PASS(_, nir, nir_opt_remove_phis);

   NIR_PASS(_, nir, nir_lower_vars_to_explicit_types, nir_var_mem_shared,
            shared_type_info);
   NIR_PASS(_, nir, nir_lower_explicit_io, nir_var_mem_shared,
            nir_address_format_32bit_offset);

   struct brw_cs_prog_data prog_data;
   memset(&prog_data, 0, sizeof(prog_data));
   NIR_PASS(_, nir, brw_nir_lower_cs_intrinsics, &devinfo, &prog_data);
   NIR_PASS(_, nir, nir_shader_intrinsics_pass, lower_base_workgroup_id,
            nir_metadata_control_flow, NULL);

   /* Push layout: user push constants first (padded to a register), then
    * (Gfx12.0) the subgroup id in its own register. */
   unsigned user_push = 0;
   nir_foreach_variable_with_modes(var, nir, nir_var_mem_push_const)
      user_push = MAX2(user_push, glsl_get_explicit_size(var->type, false));
   /* nir_lower_explicit_io removed the vars; recover from intrinsic ranges */
   nir_foreach_function_impl(impl, nir) {
      nir_foreach_block(block, impl) {
         nir_foreach_instr(instr, block) {
            if (instr->type != nir_instr_type_intrinsic) continue;
            nir_intrinsic_instr *in = nir_instr_as_intrinsic(instr);
            if (in->intrinsic == nir_intrinsic_load_push_constant)
               user_push = MAX2(user_push, nir_intrinsic_base(in) + nir_intrinsic_range(in));
         }
      }
   }
   unsigned user_push_aligned = align(user_push, 32);
   NIR_PASS(_, nir, nir_shader_intrinsics_pass, lower_push_instr,
            nir_metadata_control_flow, NULL);

   bool uses_subgroup_id =
      BITSET_TEST(nir->info.system_values_read, SYSTEM_VALUE_SUBGROUP_ID);
   nir_shader_gather_info(nir, nir_shader_get_entrypoint(nir));
   uses_subgroup_id = false;
   nir_foreach_function_impl(impl, nir) {
      nir_foreach_block(block, impl) {
         nir_foreach_instr(instr, block) {
            if (instr->type != nir_instr_type_intrinsic) continue;
            if (nir_instr_as_intrinsic(instr)->intrinsic == nir_intrinsic_load_subgroup_id)
               uses_subgroup_id = true;
         }
      }
   }

   int subgroup_id_index = -1;
   unsigned push_bytes = user_push_aligned;
   if (devinfo.verx10 < 125 && uses_subgroup_id) {
      NIR_PASS(_, nir, brw_nir_lower_cs_subgroup_id, &devinfo, user_push_aligned);
      subgroup_id_index = user_push_aligned / 4;
      push_bytes += 32;
   }
   prog_data.base.push_sizes[0] = push_bytes;
   brw_cs_fill_push_const_info(&devinfo, &prog_data, subgroup_id_index);

   union brw_any_prog_key key;
   memset(&key, 0, sizeof(key));
   struct genisa_stats stats[3] = {};
   struct brw_compile_params params = {};
   params.mem_ctx = mem;
   params.nir = nir;
   params.key = &key.cs.base;
   params.prog_data = &prog_data.base;
   params.stats = stats;
   params.debug_flag = DEBUG_CS;
   const unsigned *program = brw_compile(compiler, &params);
   if (!program) {
      fprintf(stderr, "brw_compile failed: %s\n", params.error_str ? params.error_str : "?");
      return 1;
   }

   std::string bin = std::string(out) + ".bin";
   FILE *f = fopen(bin.c_str(), "wb");
   fwrite(program, 1, prog_data.base.program_size, f);
   fclose(f);

   std::string js = std::string(out) + ".json";
   f = fopen(js.c_str(), "w");
   fprintf(f, "{\n");
   fprintf(f, "  \"pci_id\": %d,\n", pci_id);
   fprintf(f, "  \"verx10\": %d,\n", devinfo.verx10);
   fprintf(f, "  \"program_size\": %u,\n", prog_data.base.program_size);
   fprintf(f, "  \"prog_mask\": %u,\n", prog_data.prog_mask);
   fprintf(f, "  \"prog_offset\": [%u, %u, %u],\n",
           prog_data.prog_offset[0], prog_data.prog_offset[1], prog_data.prog_offset[2]);
   fprintf(f, "  \"prog_spilled\": %u,\n", prog_data.prog_spilled);
   fprintf(f, "  \"local_size\": [%u, %u, %u],\n",
           prog_data.local_size[0], prog_data.local_size[1], prog_data.local_size[2]);
   fprintf(f, "  \"uses_barrier\": %s,\n", prog_data.uses_barrier ? "true" : "false");
   fprintf(f, "  \"total_shared\": %u,\n", prog_data.base.total_shared);
   fprintf(f, "  \"total_scratch\": %u,\n", prog_data.base.total_scratch);
   fprintf(f, "  \"user_push_bytes\": %u,\n", user_push);
   fprintf(f, "  \"push_bytes\": %u,\n", push_bytes);
   fprintf(f, "  \"subgroup_id_index\": %d,\n", subgroup_id_index);
   fprintf(f, "  \"cross_thread_dwords\": %u,\n", prog_data.push.cross_thread.dwords);
   fprintf(f, "  \"cross_thread_regs\": %u,\n", prog_data.push.cross_thread.regs);
   fprintf(f, "  \"per_thread_dwords\": %u,\n", prog_data.push.per_thread.dwords);
   fprintf(f, "  \"per_thread_regs\": %u,\n", prog_data.push.per_thread.regs);
   fprintf(f, "  \"dispatch_grf_start_reg\": %u,\n", prog_data.base.dispatch_grf_start_reg);
   fprintf(f, "  \"generate_local_id\": %u,\n", prog_data.generate_local_id);
   fprintf(f, "  \"walk_order\": %u,\n", (unsigned)prog_data.walk_order);
   fprintf(f, "  \"simd_size\": %u\n", prog_data.prog_mask);
   fprintf(f, "}\n");
   fclose(f);

   ralloc_free(mem);
   glsl_type_singleton_decref();
   return 0;
}
