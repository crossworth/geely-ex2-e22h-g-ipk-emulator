#include <dlfcn.h>
#include <stdio.h>

int main(int argc, char **argv, char **envp)
{
    if (argc < 2) {
        fputs("Usage: utm-qemu qemu-framework [qemu options]\n", stderr);
        return 2;
    }
    void *qemu = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!qemu) {
        fprintf(stderr, "Load the ARM framework from UTM: %s\n", dlerror());
        return 1;
    }
    void (*init)(int, char **, char **) = dlsym(qemu, "qemu_init");
    int (*loop)(void) = dlsym(qemu, "qemu_main_loop");
    void (*cleanup)(int) = dlsym(qemu, "qemu_cleanup");
    if (!init || !loop || !cleanup) {
        fputs("The UTM QEMU framework entry points are unavailable\n", stderr);
        return 1;
    }
    argv[1] = argv[0];
    init(argc - 1, argv + 1, envp);
    int result = loop();
    cleanup(result);
    return result;
}
