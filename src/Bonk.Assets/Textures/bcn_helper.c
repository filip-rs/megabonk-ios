/* Small C wrapper around bcdec for decoding BC1/BC3/BC7 blocks into an RGBA8 image. */
#include <stddef.h>
#include <stdint.h>
#define BCDEC_IMPLEMENTATION
#include "bcdec.h"

void bonk_decode_bcn(int format, const unsigned char* src, int w, int h, unsigned char* dst)
{
    int bw = (w + 3) >> 2;
    int bh = (h + 3) >> 2;
    int block_size = (format == 1) ? 8 : 16;
    for (int by = 0; by < bh; by++)
    {
        for (int bx = 0; bx < bw; bx++)
        {
            unsigned char block[64];
            const unsigned char* src_block = src + (size_t)(by * bw + bx) * block_size;
            if (format == 1) bcdec_bc1(src_block, block, 16);
            else if (format == 3) bcdec_bc3(src_block, block, 16);
            else if (format == 7) bcdec_bc7(src_block, block, 16);
            else continue;
            for (int y = 0; y < 4; y++)
            {
                int py = by * 4 + y;
                if (py >= h) break;
                for (int x = 0; x < 4; x++)
                {
                    int px = bx * 4 + x;
                    if (px >= w) break;
                    unsigned char* d = dst + ((size_t)py * w + px) * 4;
                    const unsigned char* s = block + (y * 4 + x) * 4;
                    d[0] = s[0]; d[1] = s[1]; d[2] = s[2]; d[3] = s[3];
                }
            }
        }
    }
}
