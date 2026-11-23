#include "../../src/QuickClip.Capture/DiscordLayout.h"
#include <cassert>
#include <cmath>
#include <iostream>

using namespace qc;

namespace {
void Equal(DiscordRect actual, DiscordRect expected)
{
    assert(actual.left == expected.left && actual.top == expected.top &&
        actual.right == expected.right && actual.bottom == expected.bottom);
}

void MainWithPopouts()
{
    auto main = PlanDiscordLayout(1920, 1080, false, 60, 0, 1);
    Equal(main.tiles[0], {0, 0, 1920, 1080});
    assert(main.main && !main.wide && main.count == 1);
    auto one = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b00011);
    Equal(one.tiles[0], {0, 0, 1512, 1080});
    Equal(one.tiles[1], {1512, 0, 2520, 1080});
    auto two = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b00111);
    Equal(two.tiles[0], {504, 0, 2016, 1080});
    Equal(two.tiles[1], {0, 0, 504, 1080});
    Equal(two.tiles[2], {2016, 0, 2520, 1080});
    auto three = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b10111);
    Equal(three.tiles[1], {0, 0, 504, 1080});
    Equal(three.tiles[2], {2016, 0, 2520, 540});
    Equal(three.tiles[4], {2016, 540, 2520, 1080});
    auto four = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b11111);
    Equal(four.tiles[1], {0, 0, 504, 540});
    Equal(four.tiles[2], {0, 540, 504, 1080});
    Equal(four.tiles[3], {2016, 0, 2520, 540});
    Equal(four.tiles[4], {2016, 540, 2520, 1080});
    assert(four.main && four.wide && four.count == 5);
}

void PopoutOnlyAndRestore()
{
    auto none = PlanDiscordLayout(2520, 1080, true, 60, 0, 0);
    auto one = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b10000);
    Equal(none.area, {300, 0, 2220, 1080});
    assert(!none.main && !none.wide && none.count == 0);
    Equal(one.area, none.area);
    Equal(one.tiles[4], one.area);
    auto two = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b10010);
    Equal(two.tiles[1], {300, 0, 1260, 1080});
    Equal(two.tiles[4], {1260, 0, 2220, 1080});
    auto three = PlanDiscordLayout(1920, 1080, false, 60, -1, 0b01101);
    Equal(three.tiles[0], {0, 0, 960, 1080});
    Equal(three.tiles[2], {960, 0, 1920, 540});
    Equal(three.tiles[3], {960, 540, 1920, 1080});
    auto four = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b11110);
    Equal(four.tiles[1], {300, 0, 1260, 540});
    Equal(four.tiles[2], {1260, 0, 2220, 540});
    Equal(four.tiles[3], {300, 540, 1260, 1080});
    Equal(four.tiles[4], {1260, 540, 2220, 1080});
    auto restored = PlanDiscordLayout(2520, 1080, true, 60, 0, 0b11111);
    Equal(restored.area, {0, 0, 2520, 1080});
    assert(restored.main && restored.wide && restored.count == 5);
}

void FixedCanvasAndAspectFit()
{
    auto latePopouts = PlanDiscordLayout(1920, 1080, false, 60, 0, 0b11111);
    Equal(latePopouts.area, {0, 0, 1920, 1080});
    Equal(latePopouts.tiles[0], {384, 0, 1536, 1080});
    assert(!latePopouts.wide && latePopouts.count == 5);
    auto narrow = PlanDiscordLayout(1920, 1080, false, 10, 0, 0b00011);
    auto wide = PlanDiscordLayout(1920, 1080, false, 90, 0, 0b00011);
    Equal(narrow.tiles[0], {0, 0, 768, 1080});
    Equal(wide.tiles[0], {0, 0, 1536, 1080});
    auto landscape = FitDiscordSource(latePopouts.tiles[0], 1920, 1080);
    assert(landscape.x == 384 && landscape.y == 216 && landscape.width == 1152 && landscape.height == 648);
    auto portrait = FitDiscordSource(latePopouts.tiles[1], 720, 1280);
    assert(std::abs(portrait.width / portrait.height - 720.f / 1280) < 0.0001f);
    assert(portrait.height == 540 && portrait.x > 0 && portrait.y == 0);
}

void Freshness()
{
    DiscordFrameState state;
    assert(!state.Drawable(100));
    state.Invalidate(101);
    assert(!state.CanAccept(100, 102));
    assert(!state.CanAccept(103, 102));
    assert(state.CanAccept(102, 102));
    state.Accept(102);
    assert(!state.CanAccept(102, 103));
    assert(state.Drawable(102 + DiscordFrameLifetime - 1));
    assert(!state.Drawable(102 + DiscordFrameLifetime));
    assert(!state.CanAccept(103, 103 + DiscordFrameLifetime));
    const auto restored = 200 + DiscordFrameLifetime;
    state.Invalidate(restored);
    assert(!state.Drawable(restored) && !state.CanAccept(restored - 1, restored));
    assert(state.CanAccept(restored, restored));
    state.Accept(restored);
    assert(state.Drawable(restored));
}
}

int main()
{
    MainWithPopouts();
    PopoutOnlyAndRestore();
    FixedCanvasAndAspectFit();
    Freshness();
    std::cout << "4 Discord layout and freshness fixtures passed\n";
}
