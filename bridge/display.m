#import <Cocoa/Cocoa.h>
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <stdatomic.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

#include "screen.h"

static void release_pixels(void *info, const void *pixels, size_t size)
{
    (void)info;
    (void)size;
    free((void *)pixels);
}

@interface IPKDisplayView : NSView {
    const _Atomic uint32_t *sequence;
    const unsigned char *pixels;
    const _Atomic uint8_t *backlight;
    const _Atomic uint8_t *panelReady;
    uint8_t lastBacklight;
    uint32_t lastFrame;
    uint32_t drawnFrame;
    CGImageRef image;
    CGColorSpaceRef colorSpace;
    unsigned drawnCount;
    NSTimeInterval reportTime;
}
- (instancetype)initWithFrames:(const void *)frames backlight:(const void *)light
                     panelReady:(const void *)ready;
- (void)refresh;
@end

@implementation IPKDisplayView
- (instancetype)initWithFrames:(const void *)frames backlight:(const void *)light
                     panelReady:(const void *)ready
{
    self = [super initWithFrame:NSMakeRect(0, 0, IPK_WIDTH, IPK_HEIGHT)];
    if (self) {
        sequence = frames;
        pixels = (const unsigned char *)frames + IPK_PIXEL_OFFSET;
        backlight = light;
        panelReady = ready;
        lastBacklight = UINT8_MAX;
        colorSpace = CGColorSpaceCreateDeviceRGB();
    }
    return self;
}

- (void)dealloc
{
    if (image)
        CGImageRelease(image);
    CGColorSpaceRelease(colorSpace);
}

- (BOOL)isOpaque
{
    return YES;
}

- (void)refresh
{
    uint8_t light = backlight ? atomic_load_explicit(backlight, memory_order_relaxed) : UINT8_MAX;
    if (panelReady && !atomic_load_explicit(panelReady, memory_order_relaxed)) {
        light = 0;
    }
    if (light != lastBacklight) {
        lastBacklight = light;
        self.needsDisplay = YES;
    }
    uint32_t frame = atomic_load_explicit(sequence, memory_order_acquire);
    if (!frame) {
        if (image) {
            CGImageRelease(image);
            image = NULL;
            lastFrame = drawnFrame = drawnCount = 0;
            reportTime = 0;
            self.needsDisplay = YES;
        }
        return;
    }
    if ((frame & 1) || frame == lastFrame)
        return;
    void *copy = malloc(IPK_FRAME_BYTES);
    if (!copy)
        return;
    memcpy(copy, pixels, IPK_FRAME_BYTES);
    atomic_thread_fence(memory_order_acq_rel);
    if (frame != atomic_load_explicit(sequence, memory_order_acquire)) {
        free(copy);
        return;
    }

    CGDataProviderRef provider = CGDataProviderCreateWithData(NULL, copy, IPK_FRAME_BYTES,
                                                             release_pixels);
    if (!provider) {
        free(copy);
        return;
    }
    CGImageRef next = CGImageCreate(IPK_WIDTH, IPK_HEIGHT, 8, 32, IPK_WIDTH * 4, colorSpace,
                                   kCGBitmapByteOrder32Little | kCGImageAlphaNoneSkipFirst,
                                   provider, NULL, false, kCGRenderingIntentDefault);
    CGDataProviderRelease(provider);
    if (!next)
        return;
    if (image)
        CGImageRelease(image);
    image = next;
    lastFrame = frame;
    self.needsDisplay = YES;
}

- (void)drawRect:(NSRect)dirtyRect
{
    if (!image) {
        [NSColor.blackColor setFill];
        NSRectFill(dirtyRect);
        return;
    }
    CGContextRef context = NSGraphicsContext.currentContext.CGContext;
    CGContextDrawImage(context, self.bounds, image);
    if (lastBacklight != UINT8_MAX) {
        CGFloat gain = pow(lastBacklight / (double)UINT8_MAX, 1.0 / 2.2);
        CGContextSetGrayFillColor(context, 0, 1 - gain);
        CGContextFillRect(context, dirtyRect);
    }
    if (lastFrame == drawnFrame)
        return;
    drawnFrame = lastFrame;
    drawnCount++;
    NSTimeInterval now = NSProcessInfo.processInfo.systemUptime;
    if (!reportTime)
        reportTime = now;
    if (now - reportTime >= 6) {
        printf("IPK window displayed %.1f FPS\n", drawnCount / (now - reportTime));
        fflush(stdout);
        reportTime = now;
        drawnCount = 0;
    }
}
@end

@interface IPKDisplayDelegate : NSObject <NSApplicationDelegate>
@end

@implementation IPKDisplayDelegate
- (BOOL)applicationShouldTerminateAfterLastWindowClosed:(NSApplication *)application
{
    (void)application;
    return YES;
}
@end

static void *map_state_byte(const char *path)
{
    int fd = open(path, O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return MAP_FAILED;
    struct stat info;
    void *mapping = MAP_FAILED;
    if (fstat(fd, &info) == 0 && info.st_size == 1)
        mapping = mmap(NULL, 1, PROT_READ, MAP_SHARED, fd, 0);
    close(fd);
    return mapping;
}

int main(int argc, char **argv)
{
    if (argc < 2 || argc > 5) {
        fprintf(stderr, "Usage: ipk-display guest-ram.bin [framebuffer-offset [backlight-file [panel-ready-file]]]\n");
        return EXIT_FAILURE;
    }
    off_t offset = IPK_SCREEN_OFFSET;
    if (argc >= 3) {
        char *end;
        errno = 0;
        long long value = strtoll(argv[2], &end, 10);
        if (errno || end == argv[2] || *end || value < 0) {
            fprintf(stderr, "Invalid framebuffer offset: %s\n", argv[2]);
            return EXIT_FAILURE;
        }
        offset = value;
    }
    int fd = open(argv[1], O_RDONLY | O_CLOEXEC);
    if (fd < 0) {
        perror("Open guest video memory");
        return EXIT_FAILURE;
    }
    struct stat info;
    if (fstat(fd, &info) < 0 || offset > info.st_size ||
        info.st_size - offset < IPK_SCREEN_MIB * IPK_MIB) {
        fputs("Framebuffer lies outside guest video memory\n", stderr);
        close(fd);
        return EXIT_FAILURE;
    }
    void *frames = mmap(NULL, IPK_SCREEN_MIB * IPK_MIB, PROT_READ,
                        MAP_SHARED, fd, offset);
    close(fd);
    if (frames == MAP_FAILED) {
        perror("Map guest video memory");
        return EXIT_FAILURE;
    }
    void *light = NULL;
    void *ready = NULL;
    if (argc >= 4 && strcmp(argv[3], "-")) {
        light = map_state_byte(argv[3]);
        if (light == MAP_FAILED) {
            fputs("Could not map one-byte backlight file\n", stderr);
            munmap(frames, IPK_SCREEN_MIB * IPK_MIB);
            return EXIT_FAILURE;
        }
    }
    if (argc == 5) {
        ready = map_state_byte(argv[4]);
        if (ready == MAP_FAILED) {
            fputs("Could not map one-byte panel-ready file\n", stderr);
            if (light)
                munmap(light, 1);
            munmap(frames, IPK_SCREEN_MIB * IPK_MIB);
            return EXIT_FAILURE;
        }
    }
    @autoreleasepool {
        NSApplication *app = NSApplication.sharedApplication;
        static IPKDisplayDelegate *delegate;
        delegate = [IPKDisplayDelegate new];
        app.delegate = delegate;
        [app setActivationPolicy:NSApplicationActivationPolicyRegular];
        NSWindowStyleMask style = NSWindowStyleMaskTitled | NSWindowStyleMaskClosable |
                                  NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable;
        NSWindow *window = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, 1200, 300)
                                                      styleMask:style
                                                        backing:NSBackingStoreBuffered defer:NO];
        window.title = @"IPK · Geely EX2";
        window.releasedWhenClosed = NO;
        window.contentAspectRatio = NSMakeSize(IPK_WIDTH, IPK_HEIGHT);
        window.contentMinSize = NSMakeSize(480, 120);
        IPKDisplayView *view = [[IPKDisplayView alloc] initWithFrames:frames backlight:light panelReady:ready];
        window.contentView = view;
        [window center];
        [window makeKeyAndOrderFront:nil];
        [app activate];
        NSTimer *timer = [NSTimer timerWithTimeInterval:1.0 / 120
                                             repeats:YES block:^(NSTimer *unused) {
            (void)unused;
            [view refresh];
        }];
        [NSRunLoop.mainRunLoop addTimer:timer forMode:NSRunLoopCommonModes];
        [app run];
        [timer invalidate];
    }
    munmap(frames, IPK_SCREEN_MIB * IPK_MIB);
    if (light)
        munmap(light, 1);
    if (ready)
        munmap(ready, 1);
    return EXIT_SUCCESS;
}
