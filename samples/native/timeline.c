/* Minimal C host for the Forge timeline. Game state stays in the caller. */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "forge.h"

#ifndef REQUIRED_FORGE_ABI
#define REQUIRED_FORGE_ABI 1u
#endif

/* The sample prints each structured result. The host test parses the JSON. */
static int emit(ForgeTimeline *timeline, const char *request) {
    char *result = forge_call(timeline, request);
    if (!result) return 0;
    int success = strncmp(result, "{\"data\":", 8) == 0;
    if (puts(result) == EOF) success = 0;
    forge_free(result);
    return success;
}

int main(void) {
    uint32_t version = forge_abi_version();
    if (version != REQUIRED_FORGE_ABI) {
        fprintf(stderr, "Unsupported Forge ABI: expected %u, loaded %u\n",
                (unsigned)REQUIRED_FORGE_ABI, (unsigned)version);
        return 2;
    }
    ForgeTimeline *timeline = forge_open();
    if (!timeline) return EXIT_FAILURE;
    const char *dispatch = "{\"op\":\"submit\",\"branch\":\"A\",\"key\":\"order1\","
                           "\"expected\":0,\"at\":3,\"input\":{\"action\":\"dispatch\"}}";
    int ok = emit(timeline, "{\"op\":\"init\",\"branch\":\"A\",\"data\":\"empty\"}")
          && emit(timeline, dispatch)
          && emit(timeline, dispatch)
          && emit(timeline, "{\"op\":\"advance\",\"branch\":\"A\",\"steps\":2}")
          && emit(timeline, "{\"op\":\"snapshot\",\"branch\":\"A\",\"name\":\"waiting\",\"data\":\"packed\"}")
          && emit(timeline, "{\"op\":\"fork\",\"branch\":\"A\",\"point\":\"waiting\",\"to\":\"B\"}")
          && emit(timeline, "{\"op\":\"advance\",\"branch\":\"B\",\"steps\":1}")
          && emit(timeline, "{\"op\":\"head\",\"branch\":\"A\"}")
          && emit(timeline, "{\"op\":\"advance\",\"branch\":\"A\",\"steps\":1}");
    forge_close(timeline);
    return ok ? EXIT_SUCCESS : EXIT_FAILURE;
}
