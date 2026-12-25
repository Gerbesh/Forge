#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
typedef struct ForgeTimeline ForgeTimeline;
uint32_t forge_abi_version(void);
ForgeTimeline* forge_open(void);
/* UTF-8 JSON. Calls on one handle must be serialized. */
char* forge_call(ForgeTimeline* handle, const char* request);
void forge_free(char* reply);
void forge_close(ForgeTimeline* handle);
#ifdef __cplusplus
}
#endif
