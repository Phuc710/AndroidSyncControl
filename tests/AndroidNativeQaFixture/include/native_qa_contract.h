#ifndef ANDROID_NATIVE_QA_CONTRACT_H
#define ANDROID_NATIVE_QA_CONTRACT_H

#include <stdint.h>
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

#define QA_NATIVE_MAGIC 0x51414E56u /* 'QANV' */
#define QA_NATIVE_CONTRACT_VERSION 1u

typedef struct QaFixedFrameRecord {
    uint32_t magic;
    uint32_t version;
    uint64_t sequence;
    int64_t value_sum;
    uint32_t checksum;
    uint32_t reserved;
} QaFixedFrameRecord;

typedef struct QaOwnedBuffer QaOwnedBuffer;

uint32_t qa_get_contract_abi_version(void);
uint32_t qa_compute_checksum(uint64_t sequence, int64_t value_sum);
int qa_accumulate_series(const int32_t* values, size_t count, QaFixedFrameRecord* out_record);
QaOwnedBuffer* qa_buffer_create(size_t capacity);
size_t qa_buffer_capacity(const QaOwnedBuffer* buffer);
void qa_buffer_destroy(QaOwnedBuffer* buffer);

#ifdef __cplusplus
}
#endif

#endif /* ANDROID_NATIVE_QA_CONTRACT_H */

