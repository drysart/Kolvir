// The Metal half of the HDR working-space spike. Offscreen only: this asks the GPU what it will
// render to and whether the extended-range API is present, neither of which needs a window server.
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <QuartzCore/QuartzCore.h>
#import <AppKit/AppKit.h>

static void TryFormat(id<MTLDevice> device, MTLPixelFormat format, const char *label)
{
    MTLTextureDescriptor *descriptor = [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:format
                                                                                          width:256
                                                                                         height:64
                                                                                      mipmapped:NO];
    descriptor.usage = MTLTextureUsageRenderTarget | MTLTextureUsageShaderRead;
    descriptor.storageMode = MTLStorageModePrivate;

    id<MTLTexture> texture = [device newTextureWithDescriptor:descriptor];
    printf("  %-16s render target: %s\n", label, texture != nil ? "created" : "REFUSED");
}

int main(int argc, const char *argv[])
{
    @autoreleasepool
    {
        id<MTLDevice> device = MTLCreateSystemDefaultDevice();

        if (device == nil)
        {
            printf("MTLCreateSystemDefaultDevice returned nil: no Metal device\n");
            return 1;
        }

        printf("device: %s\n", [[device name] UTF8String]);
        printf("  unified memory: %s\n", device.hasUnifiedMemory ? "yes" : "no");
        printf("  supportsFamily Apple7: %s\n", [device supportsFamily:MTLGPUFamilyApple7] ? "yes" : "no");
        printf("  supportsFamily Apple9: %s\n", [device supportsFamily:MTLGPUFamilyApple9] ? "yes" : "no");

        printf("texture formats as render targets:\n");
        TryFormat(device, MTLPixelFormatBGRA8Unorm, "BGRA8Unorm");
        TryFormat(device, MTLPixelFormatRGB10A2Unorm, "RGB10A2Unorm");
        TryFormat(device, MTLPixelFormatRGBA16Float, "RGBA16Float");
        TryFormat(device, MTLPixelFormatRGBA8Unorm_sRGB, "RGBA8Unorm_sRGB");

        printf("extended-range presentation API:\n");
        printf("  CAMetalLayer responds to setWantsExtendedDynamicRangeContent: %s\n",
               [CAMetalLayer instancesRespondToSelector:@selector(setWantsExtendedDynamicRangeContent:)] ? "yes" : "no");
        printf("  CAMetalLayer responds to setColorspace: %s\n",
               [CAMetalLayer instancesRespondToSelector:@selector(setColorspace:)] ? "yes" : "no");
        printf("  NSScreen responds to maximumPotentialExtendedDynamicRangeColorComponentValue: %s\n",
               [NSScreen instancesRespondToSelector:@selector(maximumPotentialExtendedDynamicRangeColorComponentValue)] ? "yes" : "no");

        NSArray<NSScreen *> *screens = [NSScreen screens];
        printf("  NSScreen.screens count: %lu\n", (unsigned long)screens.count);

        if (screens.count > 0)
        {
            NSScreen *screen = screens[0];
            printf("  screen maximum EDR: %.3f\n", screen.maximumPotentialExtendedDynamicRangeColorComponentValue);
        }

        CGColorSpaceRef extendedLinear = CGColorSpaceCreateWithName(kCGColorSpaceExtendedLinearSRGB);
        printf("  kCGColorSpaceExtendedLinearSRGB available: %s\n", extendedLinear != NULL ? "yes" : "no");
        CGColorSpaceRef extendedDisplayP3 = CGColorSpaceCreateWithName(CFSTR("kCGColorSpaceExtendedDisplayP3"));
        printf("  kCGColorSpaceExtendedDisplayP3 available: %s\n", extendedDisplayP3 != NULL ? "yes" : "no");

        return 0;
    }
}
