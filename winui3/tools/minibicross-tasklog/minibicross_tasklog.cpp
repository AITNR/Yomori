#include "llama.h"
#include "../../ggml/include/ggml-backend.h"
#include "../../src/llama-ext.h"

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <vector>

#if defined(_WIN32)
#define MBT_API extern "C" __declspec(dllexport)
#else
#define MBT_API extern "C" __attribute__((visibility("default")))
#endif

namespace {

constexpr int32_t kMaxTokens = 768;
constexpr int32_t kEmbeddingWidth = 19;
constexpr int32_t kSequenceWidth = 16;
constexpr int32_t kKeywordWidth = 3;
std::once_flag g_backend_once;

void quiet_log(ggml_log_level level, const char * text, void * /* user_data */) {
    if (text != nullptr && level >= GGML_LOG_LEVEL_ERROR) {
        std::fputs(text, stderr);
    }
}

void set_error(char * target, int32_t capacity, const char * message) {
    if (target == nullptr || capacity <= 0) return;
    const size_t length = std::min<size_t>(std::strlen(message), static_cast<size_t>(capacity - 1));
    std::memcpy(target, message, length);
    target[length] = '\0';
}

bool software_status(const char * text) {
    if (text == nullptr) return false;
    static const char * const names[] = {"llvmpipe", "lavapipe", "swiftshader", "basic render"};
    for (const char * name : names) {
        if (std::strstr(text, name) != nullptr) return true;
    }
    return false;
}

struct State {
    llama_model * model = nullptr;
    llama_context * context = nullptr;
    llama_batch_ext * batch = nullptr;
    ggml_backend_dev_t * devices = nullptr;
    std::string device_info;

    ~State() {
        if (batch != nullptr) llama_batch_ext_free(batch);
        if (context != nullptr) llama_free(context);
        if (model != nullptr) llama_model_free(model);
        delete[] devices;
    }
};

std::unique_ptr<State> create_state(
        const char * model_path,
        const char * device_name,
        int32_t gpu_layers) {
    if (model_path == nullptr || *model_path == '\0') throw std::runtime_error("model path is empty");
    if (device_name == nullptr || *device_name == '\0') throw std::runtime_error("device name is empty");
    if (gpu_layers <= 0) throw std::runtime_error("Vulkan layers must be offloaded");

    std::call_once(g_backend_once, [] {
        llama_backend_init();
        llama_log_set(quiet_log, nullptr);
    });
    auto state = std::make_unique<State>();
    ggml_backend_dev_t requested = ggml_backend_dev_by_name(device_name);
    if (requested == nullptr) throw std::runtime_error("requested Vulkan device is unavailable");
    const enum ggml_backend_dev_type type = ggml_backend_dev_type(requested);
    const char * description = ggml_backend_dev_description(requested);
    const char * backend = ggml_backend_dev_name(requested);
    if (type != GGML_BACKEND_DEVICE_TYPE_GPU && type != GGML_BACKEND_DEVICE_TYPE_IGPU &&
            type != GGML_BACKEND_DEVICE_TYPE_ACCEL) {
        throw std::runtime_error("requested device is not a GPU");
    }
    if (software_status(description) || software_status(backend)) {
        throw std::runtime_error("software Vulkan device is not allowed");
    }

    state->devices = new ggml_backend_dev_t[2];
    state->devices[0] = requested;
    state->devices[1] = nullptr;
    llama_model_params model_params = llama_model_default_params();
    model_params.n_gpu_layers = gpu_layers;
    model_params.devices = state->devices;
    model_params.split_mode = LLAMA_SPLIT_MODE_NONE;
    model_params.main_gpu = 0;
    state->model = llama_model_load_from_file(model_path, model_params);
    if (state->model == nullptr) throw std::runtime_error("failed to load MiniYuanYuan model");

    char architecture[64] = {};
    if (llama_model_meta_val_str(state->model, "general.architecture", architecture, sizeof(architecture)) <= 0 ||
            std::strcmp(architecture, "minibicross") != 0) {
        throw std::runtime_error("model is not MiniYuanYuan");
    }
    if (llama_model_n_embd_out(state->model) != kEmbeddingWidth) {
        throw std::runtime_error("model output width is not 19");
    }
    bool selected = false;
    const int32_t device_count = llama_model_n_devices(state->model);
    for (int32_t index = 0; index < device_count; index++) {
        if (llama_model_get_device(state->model, index) == requested) selected = true;
    }
    if (!selected) throw std::runtime_error("model did not load on requested Vulkan device");

    llama_context_params context_params = llama_context_default_params();
    context_params.n_ctx = kMaxTokens;
    context_params.n_batch = kMaxTokens;
    context_params.n_ubatch = kMaxTokens;
    context_params.n_seq_max = 1;
    context_params.n_outputs_max = kMaxTokens;
    context_params.n_outputs_max_per_seq = kMaxTokens;
    context_params.n_threads = 1;
    context_params.n_threads_batch = 1;
    context_params.embeddings = true;
    context_params.pooling_type = LLAMA_POOLING_TYPE_NONE;
    context_params.attention_type = LLAMA_ATTENTION_TYPE_CAUSAL;
    state->context = llama_init_from_model(state->model, context_params);
    if (state->context == nullptr) throw std::runtime_error("failed to create MiniYuanYuan context");
    if (llama_n_ctx(state->context) < static_cast<uint32_t>(kMaxTokens)) {
        throw std::runtime_error("MiniYuanYuan context is too small");
    }
    state->batch = llama_batch_ext_init(state->context);
    if (state->batch == nullptr) throw std::runtime_error("failed to create MiniYuanYuan batch");
    state->device_info = std::string(description != nullptr ? description : "Vulkan") +
        " (" + (backend != nullptr ? backend : "Vulkan") + ", llama.cpp MiniYuanYuan)";
    return state;
}

int32_t evaluate(State & state, const int32_t * tokens, int32_t count, float * sequence, float * keywords) {
    if (tokens == nullptr || sequence == nullptr || keywords == nullptr) return -11;
    if (count <= 0 || count > kMaxTokens) return -12;
    llama_batch_ext_clear(state.batch);
    llama_memory_t memory = llama_get_memory(state.context);
    if (memory == nullptr) return -13;
    llama_memory_clear(memory, true);

    for (int32_t index = 0; index < count; index++) {
        const int32_t batch_index = llama_batch_ext_add_token(state.batch, 0, tokens[index]);
        if (batch_index < 0) return -14;
        const llama_pos position = static_cast<llama_pos>(index);
        if (!llama_batch_ext_set_pos(state.batch, batch_index, &position)) return -15;
        if (!llama_batch_ext_set_output_embd(state.batch, batch_index, true)) return -16;
    }
    const int32_t status = llama_process(state.context, LLAMA_PROCESS_TYPE_DECODE, state.batch);
    if (status != 0) return status;
    llama_synchronize(state.context);

    for (int32_t index = 0; index < count; index++) {
        float * embedding = llama_get_embeddings_ith(state.context, index);
        if (embedding == nullptr) return -17;
        if (index == count - 1) {
            std::memcpy(sequence, embedding, kSequenceWidth * sizeof(float));
        }
        std::memcpy(keywords + static_cast<size_t>(index) * kKeywordWidth,
            embedding + kSequenceWidth, kKeywordWidth * sizeof(float));
    }
    return 0;
}

} // namespace

MBT_API void * minibicross_tasklog_create(
        const char * model_path,
        const char * device_name,
        int32_t gpu_layers,
        char * error,
        int32_t error_capacity) {
    try {
        return create_state(model_path, device_name, gpu_layers).release();
    } catch (const std::exception & exception) {
        set_error(error, error_capacity, exception.what());
        return nullptr;
    } catch (...) {
        set_error(error, error_capacity, "unknown MiniYuanYuan initialization failure");
        return nullptr;
    }
}

MBT_API void minibicross_tasklog_destroy(void * handle) {
    delete static_cast<State *>(handle);
}

MBT_API int32_t minibicross_tasklog_eval(
        void * handle,
        const int32_t * tokens,
        int32_t count,
        float * sequence_logits,
        float * keyword_logits,
        char * error,
        int32_t error_capacity) {
    if (handle == nullptr) {
        set_error(error, error_capacity, "MiniYuanYuan runtime is not initialized");
        return -10;
    }
    try {
        return evaluate(*static_cast<State *>(handle), tokens, count, sequence_logits, keyword_logits);
    } catch (const std::exception & exception) {
        set_error(error, error_capacity, exception.what());
        return -20;
    } catch (...) {
        set_error(error, error_capacity, "unknown MiniYuanYuan evaluation failure");
        return -21;
    }
}

MBT_API int32_t minibicross_tasklog_device_info(
        void * handle,
        char * output,
        int32_t output_capacity) {
    if (handle == nullptr || output == nullptr || output_capacity <= 0) return -1;
    const std::string & value = static_cast<State *>(handle)->device_info;
    const size_t length = std::min<size_t>(value.size(), static_cast<size_t>(output_capacity - 1));
    std::memcpy(output, value.data(), length);
    output[length] = '\0';
    return static_cast<int32_t>(length);
}
