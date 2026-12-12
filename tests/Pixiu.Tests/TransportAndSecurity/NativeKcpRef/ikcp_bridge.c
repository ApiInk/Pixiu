/*
 * Test-only thin C ABI bridge over unmodified official skywind3000/kcp (ikcp.h / ikcp.c).
 * Compiled exclusively inside Pixiu.Tests to verify real cross-implementation wire
 * interoperability between C# PixiuKcpEngine and reference C ikcp.
 * Never packaged into any Pixiu.* NuGet library.
 */
#include <stdlib.h>
#include <stdint.h>
#include "ikcp.h"

#if defined(_WIN32)
#define PIXIU_EXPORT __declspec(dllexport)
#else
#define PIXIU_EXPORT __attribute__((visibility("default")))
#endif

typedef int (*pixiu_kcp_output_cb)(const char *buf, int len, void *user);

typedef struct pixiu_ikcp_handle {
    ikcpcb *kcp;
    pixiu_kcp_output_cb cb;
    void *user;
} pixiu_ikcp_handle;

static int pixiu_ikcp_output_trampoline(const char *buf, int len, ikcpcb *kcp, void *user) {
    (void)kcp;
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)user;
    if (h != NULL && h->cb != NULL) {
        return h->cb(buf, len, h->user);
    }
    return 0;
}

PIXIU_EXPORT void *pixiu_ikcp_create(uint32_t conv, void *user, pixiu_kcp_output_cb cb) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)malloc(sizeof(pixiu_ikcp_handle));
    if (h == NULL) {
        return NULL;
    }
    h->cb = cb;
    h->user = user;
    h->kcp = ikcp_create((IUINT32)conv, h);
    if (h->kcp == NULL) {
        free(h);
        return NULL;
    }
    ikcp_setoutput(h->kcp, pixiu_ikcp_output_trampoline);
    return h;
}

PIXIU_EXPORT void pixiu_ikcp_release(void *handle) {
    if (handle == NULL) {
        return;
    }
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    if (h->kcp != NULL) {
        ikcp_release(h->kcp);
        h->kcp = NULL;
    }
    free(h);
}

PIXIU_EXPORT int pixiu_ikcp_nodelay(void *handle, int nodelay, int interval, int resend, int nc) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_nodelay(h->kcp, nodelay, interval, resend, nc);
}

PIXIU_EXPORT void pixiu_ikcp_set_stream(void *handle, int stream) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    h->kcp->stream = stream;
}

PIXIU_EXPORT int pixiu_ikcp_wndsize(void *handle, int sndwnd, int rcvwnd) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_wndsize(h->kcp, sndwnd, rcvwnd);
}

PIXIU_EXPORT int pixiu_ikcp_setmtu(void *handle, int mtu) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_setmtu(h->kcp, mtu);
}

PIXIU_EXPORT void pixiu_ikcp_set_minrto(void *handle, int minrto) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    h->kcp->rx_minrto = minrto;
}

PIXIU_EXPORT int pixiu_ikcp_send(void *handle, const char *buf, int len) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_send(h->kcp, buf, len);
}

PIXIU_EXPORT int pixiu_ikcp_recv(void *handle, char *buf, int len) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_recv(h->kcp, buf, len);
}

PIXIU_EXPORT int pixiu_ikcp_peeksize(void *handle) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_peeksize(h->kcp);
}

PIXIU_EXPORT int pixiu_ikcp_input(void *handle, const char *data, int size) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_input(h->kcp, data, (long)size);
}

PIXIU_EXPORT void pixiu_ikcp_update(void *handle, uint32_t current) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    ikcp_update(h->kcp, (IUINT32)current);
}

PIXIU_EXPORT void pixiu_ikcp_flush(void *handle) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    ikcp_flush(h->kcp);
}

PIXIU_EXPORT int pixiu_ikcp_waitsnd(void *handle) {
    pixiu_ikcp_handle *h = (pixiu_ikcp_handle *)handle;
    return ikcp_waitsnd(h->kcp);
}
