// A two-function bridge so the C# probe can hand SkiaSharp a real Metal device, queue and texture
// without C# having to speak the Objective-C runtime.
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>

void *kolvir_mtl_device(void)
{
    return (__bridge void *)MTLCreateSystemDefaultDevice();
}

void *kolvir_mtl_queue(void)
{
    id<MTLDevice> device = MTLCreateSystemDefaultDevice();
    return (__bridge void *)[device newCommandQueue];
}

// 115 = MTLPixelFormatRGBA16Float, 90 = MTLPixelFormatRGB10A2Unorm, 80 = MTLPixelFormatBGRA8Unorm
void *kolvir_mtl_texture(int width, int height, int pixelFormat)
{
    id<MTLDevice> device = MTLCreateSystemDefaultDevice();

    MTLTextureDescriptor *descriptor =
        [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:(MTLPixelFormat)pixelFormat
                                                           width:(NSUInteger)width
                                                          height:(NSUInteger)height
                                                       mipmapped:NO];
    descriptor.usage = MTLTextureUsageRenderTarget | MTLTextureUsageShaderRead;
    descriptor.storageMode = MTLStorageModePrivate;

    return (__bridge void *)[device newTextureWithDescriptor:descriptor];
}
