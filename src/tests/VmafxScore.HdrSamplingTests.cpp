#include <cmath>
#include <iostream>

#include "../vmafx-score/hdr_sampling.h"

static int failures = 0;

static void expect_near(const char *name, float actual, float expected)
{
    if (std::fabs(actual - expected) > 0.0001f) {
        std::cerr << "FAIL " << name << ": expected " << expected << ", got " << actual << '\n';
        ++failures;
    } else {
        std::cout << "PASS " << name << '\n';
    }
}

int main()
{
    const unsigned short plane[] = {100, 200, 300, 400};

    // Coordinates outside the input should replicate an edge, not blend its
    // first/last sample with an adjacent pixel/chroma row.
    expect_near("luma top-left edge", sample_luma(plane, 2, 2, 4, -0.25f, -0.25f), 100.0f);
    expect_near("luma bottom-right edge", sample_luma(plane, 2, 2, 4, 1.75f, 1.75f), 400.0f);
    expect_near("chroma top-left edge", sample_plane(plane, 2, 2, 4, -0.5f, 0.0f), 100.0f);
    expect_near("chroma bottom-right edge", sample_plane(plane, 2, 2, 4, 4.0f, 4.0f), 400.0f);

    // In-range positions retain bilinear interpolation and single-sample
    // planes remain stable even when the projected coordinate is far outside.
    expect_near("luma interior interpolation", sample_luma(plane, 2, 2, 4, 0.5f, 0.5f), 250.0f);
    expect_near("chroma interior interpolation", sample_plane(plane, 2, 2, 4, 1.0f, 1.0f), 200.0f);
    expect_near("single-sample edge", sample_plane(plane, 1, 1, 2, -100.0f, 100.0f), 100.0f);

    return failures == 0 ? 0 : 1;
}
