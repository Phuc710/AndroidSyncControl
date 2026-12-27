#include "native_qa_contract.h"

#include <new>
#include <vector>

struct QaOwnedBuffer {
    std::vector<uint8_t> data;
};

uint32_t qa_get_contract_abi_version(void) {
    return QA_NATIVE_CONTRACT_VERSION;
}

uint32_t qa_compute_checksum(uint64_t sequence, int64_t value_sum) {
    uint64_t mix = sequence ^ static_cast<uint64_t>(value_sum);
    mix ^= (mix >> 33);
    mix *= 0xff51afd7ed558ccduLL;
    mix ^= (mix >> 33);
    return static_cast<uint32_t>(mix & 0xffffffffu);
}

int qa_accumulate_series(const int32_t* values, size_t count, QaFixedFrameRecord* out_record) {
    if (out_record == nullptr) {
        return -1;
    }
    if (count > 0 && values == nullptr) {
        return -2;
    }

    int64_t sum = 0;
    for (size_t i = 0; i < count; ++i) {
        sum += static_cast<int64_t>(values[i]);
    }

    out_record->magic = QA_NATIVE_MAGIC;
    out_record->version = QA_NATIVE_CONTRACT_VERSION;
    out_record->sequence = static_cast<uint64_t>(count);
    out_record->value_sum = sum;
    out_record->checksum = qa_compute_checksum(out_record->sequence, out_record->value_sum);
    out_record->reserved = 0u;
    return 0;
}

QaOwnedBuffer* qa_buffer_create(size_t capacity) {
    if (capacity == 0 || capacity > (16u * 1024u * 1024u)) {
        return nullptr;
    }
    QaOwnedBuffer* buf = new (std::nothrow) QaOwnedBuffer();
    if (buf == nullptr) {
        return nullptr;
    }
    buf->data.assign(capacity, 0u);
    return buf;
}

size_t qa_buffer_capacity(const QaOwnedBuffer* buffer) {
    return buffer != nullptr ? buffer->data.size() : 0u;
}

void qa_buffer_destroy(QaOwnedBuffer* buffer) {
    delete buffer;
}

