// Small C wrapper around Unity's crunch decoder (crunch/crn_decomp.h): CRN data to raw DXT blocks.
// The vendored header relies on these being included first.
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include "crn_decomp.h"

extern "C" {

/// Reads the CRN header. format: crunch's crn_format (0 = DXT1, 2 = DXT5, ...). Returns 0 on failure.
int bonk_crunch_info(const void* data, unsigned size, unsigned* width, unsigned* height, unsigned* levels, unsigned* faces,
                     unsigned* bytes_per_block, unsigned* format)
{
    crnd::crn_texture_info info;
    info.m_struct_size = sizeof(info);
    if (!crnd::crnd_get_texture_info(data, size, &info)) return 0;
    *width = info.m_width;
    *height = info.m_height;
    *levels = info.m_levels;
    *faces = info.m_faces;
    *bytes_per_block = info.m_bytes_per_block;
    *format = (unsigned)info.m_format;
    return 1;
}

/// Unpacks one mip level of every face into out, face after face (each face width/4 * height/4 blocks, rounded up).
/// Returns 0 on failure.
int bonk_crunch_unpack_level(const void* data, unsigned size, unsigned level, unsigned char* out, unsigned out_size)
{
    crnd::crn_texture_info info;
    info.m_struct_size = sizeof(info);
    if (!crnd::crnd_get_texture_info(data, size, &info) || level >= info.m_levels || info.m_faces > 6) return 0;
    unsigned w = info.m_width >> level, h = info.m_height >> level;
    if (w < 1) w = 1;
    if (h < 1) h = 1;
    unsigned pitch = ((w + 3) / 4) * info.m_bytes_per_block, face = pitch * ((h + 3) / 4);
    if ((unsigned long long)face * info.m_faces > out_size) return 0;
    void* faces[6];
    for (unsigned f = 0; f < info.m_faces; f++) faces[f] = out + (size_t)f * face;
    crnd::crnd_unpack_context ctx = crnd::crnd_unpack_begin(data, size);
    if (!ctx) return 0;
    bool ok = crnd::crnd_unpack_level(ctx, faces, face, pitch, level);
    crnd::crnd_unpack_end(ctx);
    return ok ? 1 : 0;
}
}
