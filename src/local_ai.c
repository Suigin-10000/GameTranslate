#include <windows.h>
#include <fcntl.h>
#include <io.h>
#include <stdint.h>
#include <stdio.h>
#include "llama.h"
#include "ggml-backend.h"

#define API(name) static __typeof__(&name) p_##name
#define LOAD(module, name) do { \
    p_##name = (__typeof__(&name)) GetProcAddress(module, #name); \
    if (!p_##name) { fprintf(stderr, "missing export: %s\n", #name); return 1; } \
} while (0)

API(ggml_backend_load_all_from_path);
API(llama_backend_init);
API(llama_backend_free);
API(llama_model_default_params);
API(llama_model_load_from_file);
API(llama_model_free);
API(llama_context_default_params);
API(llama_init_from_model);
API(llama_free);
API(llama_model_get_vocab);
API(llama_get_memory);
API(llama_memory_clear);
API(llama_batch_get_one);
API(llama_decode);
API(llama_tokenize);
API(llama_vocab_is_eog);
API(llama_token_to_piece);
API(llama_sampler_init_greedy);
API(llama_sampler_reset);
API(llama_sampler_sample);
API(llama_sampler_free);

static int send_frame(uint32_t n, const char *text) {
    if (fwrite(&n, sizeof n, 1, stdout) != 1) return 0;
    if (text && fwrite(text, 1, n, stdout) != n) return 0;
    return fflush(stdout) == 0;
}

static uint32_t translate(struct llama_context *ctx, const struct llama_vocab *vocab,
                          struct llama_sampler *sampler, const char *prompt, uint32_t size,
                          char *result, uint32_t capacity) {
    llama_token tokens[1024];
    int32_t count = p_llama_tokenize(vocab, prompt, (int32_t)size, tokens, 1024, false, true);
    if (count <= 0) return 0;
    p_llama_memory_clear(p_llama_get_memory(ctx), false);
    p_llama_sampler_reset(sampler);
    if (p_llama_decode(ctx, p_llama_batch_get_one(tokens, count)) != 0) return 0;

    uint32_t written = 0;
    for (int i = 0; i < 512; ++i) {
        llama_token next = p_llama_sampler_sample(sampler, ctx, -1);
        if (p_llama_vocab_is_eog(vocab, next)) return written;
        int32_t bytes = p_llama_token_to_piece(vocab, next, result + written,
                                               (int32_t)(capacity - written), 0, false);
        if (bytes < 0) return 0;
        written += (uint32_t)bytes;
        if (p_llama_decode(ctx, p_llama_batch_get_one(&next, 1)) != 0) return 0;
    }
    return 0; // Keep the baseline when the model did not finish.
}

int main(void) {
    HMODULE ggml = LoadLibraryW(L"ggml.dll");
    HMODULE llama = LoadLibraryW(L"llama.dll");
    if (!ggml || !llama) return 1;
    LOAD(ggml, ggml_backend_load_all_from_path);
    LOAD(llama, llama_backend_init);
    LOAD(llama, llama_backend_free);
    LOAD(llama, llama_model_default_params);
    LOAD(llama, llama_model_load_from_file);
    LOAD(llama, llama_model_free);
    LOAD(llama, llama_context_default_params);
    LOAD(llama, llama_init_from_model);
    LOAD(llama, llama_free);
    LOAD(llama, llama_model_get_vocab);
    LOAD(llama, llama_get_memory);
    LOAD(llama, llama_memory_clear);
    LOAD(llama, llama_batch_get_one);
    LOAD(llama, llama_decode);
    LOAD(llama, llama_tokenize);
    LOAD(llama, llama_vocab_is_eog);
    LOAD(llama, llama_token_to_piece);
    LOAD(llama, llama_sampler_init_greedy);
    LOAD(llama, llama_sampler_reset);
    LOAD(llama, llama_sampler_sample);
    LOAD(llama, llama_sampler_free);
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
    p_ggml_backend_load_all_from_path(".");
    p_llama_backend_init();
    struct llama_model_params model_settings = p_llama_model_default_params();
    model_settings.n_gpu_layers = 99;
    struct llama_model *model = p_llama_model_load_from_file("Hy-MT2-1.8B-Q4_K_M.gguf", model_settings);
    if (!model) return 2;
    struct llama_context_params settings = p_llama_context_default_params();
    settings.n_ctx = 1536;
    settings.n_batch = 1024;
    settings.n_threads = settings.n_threads_batch = 3;
    struct llama_context *ctx = p_llama_init_from_model(model, settings);
    struct llama_sampler *sampler = p_llama_sampler_init_greedy();
    if (!ctx || !sampler) return 3;
    const struct llama_vocab *vocab = p_llama_model_get_vocab(model);
    if (!send_frame(UINT32_MAX, NULL)) return 4;

    char prompt[8192], result[16384];
    uint32_t size;
    while (fread(&size, sizeof size, 1, stdin) == 1) {
        if (size > sizeof prompt || fread(prompt, 1, size, stdin) != size) break;
        uint32_t count = translate(ctx, vocab, sampler, prompt, size, result, sizeof result);
        if (!send_frame(count, result)) break;
    }
    p_llama_sampler_free(sampler);
    p_llama_free(ctx);
    p_llama_model_free(model);
    p_llama_backend_free();
    return 0;
}
