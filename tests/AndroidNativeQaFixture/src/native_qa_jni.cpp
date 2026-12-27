#include <jni.h>
#include <cstdint>
#include <cstddef>
#include "native_qa_contract.h"

namespace {

constexpr jsize kMaxJniArrayElements = 4096;
constexpr jint kMaxJniBufferBytes = 64 * 1024;

// RAII guard guaranteeing ReleaseIntArrayElements on all return paths (zero leak, no global ref).
class JniIntArrayGuard final {
public:
    JniIntArrayGuard(JNIEnv* env, jintArray arr) noexcept
        : env_(env), arr_(arr), elems_(nullptr) {
        if (env_ != nullptr && arr_ != nullptr) {
            elems_ = env_->GetIntArrayElements(arr_, nullptr);
        }
    }

    ~JniIntArrayGuard() {
        if (env_ != nullptr && arr_ != nullptr && elems_ != nullptr) {
            env_->ReleaseIntArrayElements(arr_, elems_, JNI_ABORT);
        }
    }

    JniIntArrayGuard(const JniIntArrayGuard&) = delete;
    JniIntArrayGuard& operator=(const JniIntArrayGuard&) = delete;

    const jint* data() const noexcept { return elems_; }

private:
    JNIEnv* env_;
    jintArray arr_;
    jint* elems_;
};

void throwIllegalArg(JNIEnv* env, const char* msg) {
    jclass exCls = env->FindClass("java/lang/IllegalArgumentException");
    if (exCls != nullptr) {
        env->ThrowNew(exCls, msg);
        env->DeleteLocalRef(exCls);
    }
}

} // namespace

extern "C" {

JNIEXPORT jint JNICALL
Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeGetContractAbiVersion(
    JNIEnv* /*env*/, jclass /*clazz*/) {
    return static_cast<jint>(qa_get_contract_abi_version());
}

JNIEXPORT jint JNICALL
Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeComputeChecksum(
    JNIEnv* /*env*/, jclass /*clazz*/, jlong sequence, jlong value_sum) {
    return static_cast<jint>(
        qa_compute_checksum(static_cast<uint64_t>(sequence), static_cast<int64_t>(value_sum)));
}

JNIEXPORT jlong JNICALL
Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeAccumulateBounded(
    JNIEnv* env, jclass /*clazz*/, jintArray values) {
    if (env == nullptr || values == nullptr) {
        if (env != nullptr) {
            throwIllegalArg(env, "values array must not be null");
        }
        return -1L;
    }

    const jsize len = env->GetArrayLength(values);
    if (len < 0 || len > kMaxJniArrayElements) {
        throwIllegalArg(env, "values length exceeds bounded JNI limit");
        return -2L;
    }

    if (len == 0) {
        return 0L;
    }

    JniIntArrayGuard guard(env, values);
    if (guard.data() == nullptr) {
        return -3L;
    }

    QaFixedFrameRecord rec{};
    const int rc = qa_accumulate_series(
        reinterpret_cast<const int32_t*>(guard.data()),
        static_cast<size_t>(len),
        &rec);
    if (rc != 0) {
        return -4L;
    }

    return static_cast<jlong>(rec.value_sum);
}

JNIEXPORT jlong JNICALL
Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeAllocateOwnedBuffer(
    JNIEnv* env, jclass /*clazz*/, jint capacity_bytes) {
    if (capacity_bytes <= 0 || capacity_bytes > kMaxJniBufferBytes) {
        if (env != nullptr) {
            throwIllegalArg(env, "capacity_bytes out of bounded JNI range");
        }
        return 0L;
    }
    QaOwnedBuffer* buf = qa_buffer_create(static_cast<size_t>(capacity_bytes));
    return static_cast<jlong>(reinterpret_cast<uintptr_t>(buf));
}

JNIEXPORT jint JNICALL
Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeGetBufferCapacity(
    JNIEnv* /*env*/, jclass /*clazz*/, jlong handle) {
    if (handle == 0L) {
        return 0;
    }
    const auto* buf = reinterpret_cast<const QaOwnedBuffer*>(static_cast<uintptr_t>(handle));
    return static_cast<jint>(qa_buffer_capacity(buf));
}

JNIEXPORT void JNICALL
Java_com_androidsynccontrol_qa_memory_NativeQaJniBridge_nativeReleaseOwnedBuffer(
    JNIEnv* /*env*/, jclass /*clazz*/, jlong handle) {
    if (handle == 0L) {
        return;
    }
    auto* buf = reinterpret_cast<QaOwnedBuffer*>(static_cast<uintptr_t>(handle));
    qa_buffer_destroy(buf);
}

} // extern "C"

