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
    auto main = PlanDiscordLayout(1920, 1080, true, 75, 0, 1);
    Equal(main.tiles[0], {0, 0, 1920, 1080});
    assert(main.main && !main.wide && main.count == 1);
    auto one = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b00011);
    Equal(one.tiles[0], {0, 0, 1920, 1080});
    Equal(one.tiles[1], {1920, 360, 2560, 720});
    auto two = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b00111);
    Equal(two.tiles[0], {0, 0, 1920, 1080});
    Equal(two.tiles[1], {1920, 90, 2560, 450});
    Equal(two.tiles[2], {1920, 630, 2560, 990});
    auto three = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b10111);
    Equal(three.tiles[1], {1920, 0, 2560, 360});
    Equal(three.tiles[2], {1920, 360, 2560, 720});
    Equal(three.tiles[4], {1920, 720, 2560, 1080});
    auto four = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b11111);
    Equal(four.tiles[3], {1920, 720, 2560, 1080});
    Equal(four.tiles[4], {});
    assert(four.main && four.wide && four.count == 4 &&
        four.type == DiscordLayoutType::Mixed && four.displayedMask == 0b01111);
    const auto firstHidden = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b11101);
    assert(firstHidden.displayedMask == 0b11101);
    Equal(firstHidden.tiles[4], {1920, 720, 2560, 1080});
}

void PopoutOnlyAndRestore()
{
    auto none = PlanDiscordLayout(2560, 1080, true, 75, 0, 0);
    auto one = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b10000);
    Equal(none.area, {320, 0, 2240, 1080});
    assert(!none.main && none.wide && none.count == 0 && none.type == DiscordLayoutType::Placeholder);
    Equal(one.area, none.area);
    Equal(one.tiles[4], one.area);
    auto two = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b10010);
    Equal(two.tiles[1], {320, 0, 1280, 1080});
    Equal(two.tiles[4], {1280, 0, 2240, 1080});
    auto three = PlanDiscordLayout(1920, 1080, false, 75, -1, 0b01101);
    Equal(three.tiles[0], {0, 0, 1280, 1080});
    Equal(three.tiles[2], {1280, 0, 1920, 540});
    Equal(three.tiles[3], {1280, 540, 1920, 1080});
    assert(FitDiscordSource(three.tiles[0], 1920, 1080).width == 1280);
    assert(FitDiscordSource(three.tiles[2], 1920, 1080).width == 640);
    auto four = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b11110);
    Equal(four.tiles[1], {320, 0, 1280, 540});
    Equal(four.tiles[2], {1280, 0, 2240, 540});
    Equal(four.tiles[3], {320, 540, 1280, 1080});
    Equal(four.tiles[4], {1280, 540, 2240, 1080});
    assert(four.type == DiscordLayoutType::Popouts && four.displayedMask == 0b11110);
    auto restored = PlanDiscordLayout(2560, 1080, true, 75, 0, 0b11111);
    Equal(restored.area, {0, 0, 2560, 1080});
    assert(restored.main && restored.wide && restored.count == 4);
}

void FixedCanvasAndAspectFit()
{
    auto latePopouts = PlanDiscordLayout(1920, 1080, true, 75, 0, 0b11111);
    Equal(latePopouts.area, {0, 135, 1920, 945});
    Equal(latePopouts.tiles[0], {0, 135, 1440, 945});
    assert(!latePopouts.wide && latePopouts.count == 4);
    auto narrow = PlanDiscordLayout(1920, 1080, false, 10, 0, 0b00011);
    auto wide = PlanDiscordLayout(1920, 1080, false, 90, 0, 0b00011);
    Equal(narrow.tiles[0], {0, 0, 1152, 1080});
    Equal(wide.tiles[0], {0, 0, 1632, 1080});
    auto landscape = FitDiscordSource(latePopouts.tiles[0], 2560, 1080);
    assert(landscape.x == 0 && landscape.y == 236.25f && landscape.width == 1440 && landscape.height == 607.5f);
    auto portrait = FitDiscordSource(latePopouts.tiles[1], 720, 1280);
    assert(std::abs(portrait.width / portrait.height - 720.f / 1280) < 0.0001f);
    assert(portrait.height == 270 && portrait.x > 1440 && portrait.y == 135);
}

void MainOnlyResizing()
{
    auto wide = PlanDiscordLayout(2560, 1080, true, 75, 0, 1);
    auto standard = PlanDiscordLayout(1920, 1080, true, 75, 0, 1);
    Equal(wide.tiles[0], {0, 0, 2560, 1080});
    Equal(standard.tiles[0], {0, 0, 1920, 1080});
    const auto original = FitDiscordSource(wide.tiles[0], 1920, 1080);
    const auto intermediate = FitDiscordSource(wide.tiles[0], 2280, 1080);
    const auto native = FitDiscordSource(wide.tiles[0], 2560, 1080);
    const auto over = FitDiscordSource(wide.tiles[0], 3840, 1080);
    const auto laterWide = FitDiscordSource(standard.tiles[0], 3840, 1080);
    assert(original.x == 320 && original.y == 0 && original.width == 1920);
    assert(intermediate.x == 140 && intermediate.y == 0 && intermediate.width == 2280);
    assert(native.x == 0 && native.y == 0 && native.width == 2560 && native.height == 1080);
    assert(over.x == 0 && over.y == 180 && over.width == 2560 && over.height == 720);
    assert(laterWide.x == 0 && laterWide.y == 270 && laterWide.width == 1920 && laterWide.height == 540);
}

void Bounds()
{
    assert(DiscordStandardWidth(1080) == 1920 && DiscordMaximumWidth(1080) == 2560);
    assert(DiscordStandardWidth(900) == 1600 && DiscordMaximumWidth(900) == 2128);
    assert(DiscordSourceFitsBudget(3840, 1080, DiscordSourcePixelBudget));
    assert(DiscordSourceFitsBudget(5120, 1440, DiscordSourcePixelBudget));
    assert(!DiscordSourceFitsBudget(8193, 720, DiscordSourcePixelBudget));
    assert(!DiscordSourceFitsBudget(5120, 1440, 5120LL * 1440 - 1));
    assert(!DiscordSourceFitsBudget(0, 720, DiscordSourcePixelBudget));
    assert(!DiscordSourceFitsBudget(3840, 1080, 3840 * 1080 - 1));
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
    state.BeginResize(104);
    assert(state.Drawable(104));
    assert(!state.CanAccept(103, 104));
    assert(state.CanAccept(104, 104));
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

void DisplayHold()
{
    // A source moved off its authorized display keeps its last authorized frame
    // only for the normal lifetime and never accepts frames from the hold interval.
    DiscordFrameState state;
    state.Invalidate(100);
    state.Accept(110);
    for (int64_t now = 120; now < 160; now += 10) {
        state.BeginResize(now);
        assert(state.Drawable(now));
        assert(!state.CanAccept(now - 1, now));
    }
    state.BeginResize(160);
    assert(!state.Drawable(110 + DiscordFrameLifetime));
    // After rebinding, only frames newer than the last hold tick are accepted.
    assert(!state.CanAccept(155, 170));
    assert(state.CanAccept(160, 170));
}

void WindowRoles()
{
    constexpr uint64_t popup = 0x80000000, visible = 0x10000000, child = 0x40000000;
    constexpr uint64_t caption = 0x00C00000, sysmenu = 0x00080000, thick = 0x00040000, buttons = 0x00030000;
    // Electron framed main/pop-out windows.
    assert(ClassifyDiscordWindowStyle(true, visible | caption | sysmenu | thick | buttons, 0) == DiscordWindowRole::Eligible);
    assert(ClassifyDiscordWindowStyle(true, visible | thick, 0x100) == DiscordWindowRole::Eligible);
    // HTML fullscreen strips the frame; it may only continue a known identity.
    assert(ClassifyDiscordWindowStyle(true, popup | visible, 0) == DiscordWindowRole::RetainOnly);
    assert(ClassifyDiscordWindowStyle(true, visible, 0x00000100) == DiscordWindowRole::RetainOnly);
    // Overlays, tool windows, child widgets and other classes never qualify.
    assert(ClassifyDiscordWindowStyle(true, popup | visible, 0x00000080) == DiscordWindowRole::Ineligible);
    assert(ClassifyDiscordWindowStyle(true, popup | visible, 0x08000000) == DiscordWindowRole::Ineligible);
    assert(ClassifyDiscordWindowStyle(true, child | caption, 0) == DiscordWindowRole::Ineligible);
    assert(ClassifyDiscordWindowStyle(false, caption | sysmenu, 0) == DiscordWindowRole::Ineligible);
}

void EmptyFrames()
{
    assert(PlanDiscordEmptyFrame(true, true) == DiscordEmptyFrame::Wait);
    assert(PlanDiscordEmptyFrame(true, false) == DiscordEmptyFrame::Wait);
    assert(PlanDiscordEmptyFrame(false, true) == DiscordEmptyFrame::Transition);
    assert(PlanDiscordEmptyFrame(false, false) == DiscordEmptyFrame::Placeholder);
}
}

int main()
{
    MainWithPopouts();
    PopoutOnlyAndRestore();
    FixedCanvasAndAspectFit();
    MainOnlyResizing();
    Bounds();
    Freshness();
    DisplayHold();
    WindowRoles();
    EmptyFrames();
    std::cout << "9 Discord layout, source bounds, freshness, display hold, window role and transition fixtures passed\n";
}
