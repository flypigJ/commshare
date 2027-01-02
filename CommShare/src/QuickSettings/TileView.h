#pragma once

#include <windows.h>
#undef GetCurrentTime
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.UI.h>
#include <winrt/Windows.UI.Core.h>
#include <winrt/Windows.UI.Text.h>
#include <winrt/Windows.UI.ViewManagement.h>
#include <winrt/Windows.UI.Xaml.h>
#include <winrt/Windows.UI.Xaml.Automation.h>
#include <winrt/Windows.UI.Xaml.Controls.h>
#include <winrt/Windows.UI.Xaml.Controls.Primitives.h>
#include <winrt/Windows.UI.Xaml.Data.h>
#include <winrt/Windows.UI.Xaml.Input.h>
#include <winrt/Windows.UI.Xaml.Interop.h>
#include <winrt/Windows.UI.Xaml.Markup.h>
#include <winrt/Windows.UI.Xaml.Media.h>
#include <winrt/Windows.UI.Xaml.Media.Imaging.h>
#include <winrt/Windows.UI.Xaml.Media.Animation.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.System.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <functional>
#include <memory>
#include <string>
#include <vector>

namespace mobile {
namespace F = winrt::Windows::Foundation;
namespace X = winrt::Windows::UI::Xaml;
namespace C = X::Controls;
namespace M = X::Media;
namespace V = winrt::Windows::UI::ViewManagement;
using Color = winrt::Windows::UI::Color;
using Auto = X::Automation::AutomationProperties;
using Object = F::IInspectable;
using namespace std::chrono_literals;

enum class Command : BYTE { Poll, Enable, Disable, Auto, Wifi, Phone, Stop, Open, Art };
enum class Phase : BYTE { Off, Connecting, Standby, Mobile, Busy, Pair, Unavailable };
enum class Wifi : BYTE { Offline, Online, Limited };

struct Snapshot {
    BYTE version = 2;
    Phase phase = Phase::Unavailable;
    Wifi wifi{};
    BYTE route{}, bars{255}, directions{}, radio{}, hasMask{};
    wchar_t phone[64]{}, status[64]{}, total[20]{}, upload[20]{}, download[20]{};
    std::array<BYTE, 56*32> mask{};

    bool valid() const {
        return version == 2 && phase <= Phase::Pair && wifi <= Wifi::Limited &&
            route <= 2 && (bars == 255 || bars <= 5) && directions <= 3 && radio <= 5 &&
            hasMask <= 1 && !phone[63] && !status[63] && !total[19] && !upload[19] && !download[19];
    }
    bool active() const { return phase == Phase::Mobile; }
    bool ready() const { return active() || phase == Phase::Standby; }
    bool busy() const { return phase == Phase::Busy || phase == Phase::Unavailable; }
    Command toggle() const { return active() || phase == Phase::Connecting ? Command::Disable : Command::Enable; }
};
static_assert(sizeof(Snapshot) == 2176 && offsetof(Snapshot, mask) == 384);

inline X::Visibility visible(bool show) { return show ? X::Visibility::Visible : X::Visibility::Collapsed; }
inline M::SolidColorBrush brush(Color c) { return M::SolidColorBrush(c); }

class Subscriptions {
    std::vector<std::function<void()>> remove;
public:
    void add(std::function<void()> undo) { remove.push_back(std::move(undo)); }
    void clear() noexcept {
        for (auto i = remove.rbegin(); i != remove.rend(); ++i) try { (*i)(); } catch (...) {}
        remove.clear();
    }
    ~Subscriptions() { clear(); }
};

struct Palette {
    bool dark;
    Color base, ink, accent, onAccent, dim, stroke, activeHover, idleHover;
    static Palette read(X::FrameworkElement const& root) {
        bool dark = root.ActualTheme() == X::ElementTheme::Dark;
        V::UISettings ui;
        auto accent = ui.GetColorValue(dark ? V::UIColorType::AccentLight2 : V::UIColorType::AccentDark1);
        Color black{255,0,0,0}, white{255,255,255,255};
        Palette p{dark, dark ? Color{255,37,37,37} : Color{255,248,248,248},
            dark ? white : black, accent, dark ? black : white,
            dark ? Color{255,50,50,50} : Color{255,255,255,255},
            dark ? Color{24,255,255,255} : Color{23,0,0,0},
            ui.GetColorValue(dark ? V::UIColorType::AccentLight3 : V::UIColorType::Accent),
            dark ? Color{17,255,255,255} : Color{9,0,0,0}};
        if (V::AccessibilitySettings().HighContrast()) {
            p.activeHover = p.idleHover = Color{17,128,128,128};
            p.base = p.dim = ui.UIElementColor(V::UIElementType::Window);
            p.ink = p.stroke = ui.UIElementColor(V::UIElementType::WindowText);
            p.accent = ui.UIElementColor(V::UIElementType::Highlight);
            p.onAccent = ui.UIElementColor(V::UIElementType::HighlightText);
        }
        return p;
    }
};

inline C::Grid markup(const wchar_t* text) {
    return X::Markup::XamlReader::Load(winrt::hstring(text)).as<C::Grid>();
}
template <typename T = C::TextBlock>
T node(C::Grid const& root, const wchar_t* name) { return root.FindName(name).as<T>(); }

using Icons = std::array<BYTE, 64*64 + 4*40*40>;

inline void paint(C::Image const& image, int w, int h, const BYTE* mask, Color color) {
    auto bitmap = image.Source().try_as<M::Imaging::WriteableBitmap>();
    bool create = !bitmap || bitmap.PixelWidth()!=w || bitmap.PixelHeight()!=h;
    if (create) bitmap = M::Imaging::WriteableBitmap(w,h);
    auto pixels = bitmap.PixelBuffer();
    auto out = pixels.data();
    for (int i = 0; i < w*h; ++i) {
        const BYTE alpha = mask[i];
        *out++ = color.B * alpha / 255;
        *out++ = color.G * alpha / 255;
        *out++ = color.R * alpha / 255;
        *out++ = alpha;
    }
    bitmap.Invalidate();
    if (create) image.Source(bitmap);
}

inline void signal(C::Image const& image, Snapshot const& state, Color color) {
    image.Visibility(visible(state.hasMask));
    if (state.hasMask) paint(image, 56, 32, state.mask.data(), color);
}

inline constexpr wchar_t faceXaml[] = LR"xml(
<Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Width="96" Background="Transparent">
    <Grid.RowDefinitions><RowDefinition Height="Auto"/><RowDefinition Height="8"/><RowDefinition Height="32"/></Grid.RowDefinitions>
    <Grid.Resources>
        <Style TargetType="Button">
            <Setter Property="Background" Value="Transparent"/>
            <Setter Property="BorderThickness" Value="0"/>
            <Setter Property="Padding" Value="0"/>
            <Setter Property="HorizontalAlignment" Value="Stretch"/>
            <Setter Property="VerticalAlignment" Value="Stretch"/>
            <Setter Property="IsHitTestVisible" Value="False"/>
        </Style>
    </Grid.Resources>
    <Grid x:Name="Face" Height="48" CornerRadius="4" BorderThickness="1">
        <Grid.ColumnDefinitions><ColumnDefinition/><ColumnDefinition/></Grid.ColumnDefinitions>
        <Grid x:Name="SwitchArea" Background="Transparent">
            <Button x:Name="SwitchButton" AutomationProperties.Name="移动数据">
                <Grid>
                    <Image x:Name="Signal" Width="28" Height="16" Stretch="Fill"/>
                    <Image x:Name="IdleIcon" Width="20" Height="20"/>
                </Grid>
            </Button>
        </Grid>
        <Grid x:Name="MoreArea" Grid.Column="1" Background="Transparent">
            <Button x:Name="MoreButton" AutomationProperties.Name="移动数据详情">
                <TextBlock x:Name="Chevron" FontFamily="Segoe Fluent Icons" FontSize="12" Text="&#xE76C;"/>
            </Button>
        </Grid>
        <Border x:Name="Rule" Grid.ColumnSpan="2" HorizontalAlignment="Center" Width="1" IsHitTestVisible="False"/>
    </Grid>
    <StackPanel Grid.Row="2" IsHitTestVisible="False">
        <TextBlock x:Name="Label" Text="移动数据" TextAlignment="Center" FontSize="12" LineHeight="16" LineStackingStrategy="BlockLineHeight"/>
        <TextBlock x:Name="Caption" TextAlignment="Center" FontSize="12" LineHeight="16" LineStackingStrategy="BlockLineHeight" TextTrimming="CharacterEllipsis" MaxLines="1"/>
    </StackPanel>
</Grid>)xml";

inline constexpr wchar_t pageXaml[] = LR"xml(
<Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Name="CommShareMobileDataPage"
      AutomationProperties.Name="移动数据详情" Background="Transparent" XYFocusKeyboardNavigation="Enabled" TabFocusNavigation="Cycle">
    <Grid.Resources>
        <Style TargetType="Button">
            <Setter Property="HorizontalAlignment" Value="Stretch"/>
            <Setter Property="VerticalAlignment" Value="Stretch"/>
            <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
            <Setter Property="VerticalContentAlignment" Value="Center"/>
            <Setter Property="Padding" Value="0"/>
            <Setter Property="BorderThickness" Value="0"/>
            <Setter Property="Background" Value="Transparent"/>
            <Setter Property="CornerRadius" Value="4"/>
        </Style>
        <Style TargetType="TextBlock"><Setter Property="FontSize" Value="14"/></Style>
        <Style TargetType="Image" x:Key="Glyph">
            <Setter Property="Width" Value="20"/>
            <Setter Property="Height" Value="20"/>
            <Setter Property="Margin" Value="12,0"/>
            <Setter Property="VerticalAlignment" Value="Center"/>
        </Style>
        <Style TargetType="TextBlock" x:Key="Value">
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="FontSize" Value="14"/>
            <Setter Property="TextAlignment" Value="Center"/>
            <Setter Property="TextTrimming" Value="CharacterEllipsis"/>
        </Style>
        <Style TargetType="TextBlock" x:Key="Unit">
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="Opacity" Value="0.8"/>
            <Setter Property="TextAlignment" Value="Center"/>
            <Setter Property="Margin" Value="0,0,0,1"/>
        </Style>
    </Grid.Resources>
    <Grid.RowDefinitions>
        <RowDefinition Height="50"/><RowDefinition Height="1"/><RowDefinition Height="127"/>
        <RowDefinition Height="*"/><RowDefinition Height="1"/><RowDefinition Height="46"/>
    </Grid.RowDefinitions>
    <Grid Margin="12,0,16,0">
        <Grid.ColumnDefinitions><ColumnDefinition Width="40"/><ColumnDefinition/></Grid.ColumnDefinitions>
        <Button x:Name="Back" AutomationProperties.Name="返回快速设置" Height="34" VerticalAlignment="Center">
            <TextBlock FontFamily="Segoe Fluent Icons" FontSize="16" Text="&#xE72B;" TextAlignment="Center"/>
        </Button>
        <TextBlock Text="移动数据" FontWeight="SemiBold" Grid.Column="1" Margin="10,0,0,0" VerticalAlignment="Center"/>
    </Grid>
    <Border Grid.Row="1" x:Name="LineTop"/>
    <Grid x:Name="Card" Grid.Row="2" Margin="12,10,12,4" CornerRadius="6">
        <Grid.RowDefinitions><RowDefinition Height="57"/><RowDefinition Height="1"/><RowDefinition/></Grid.RowDefinitions>
        <Grid Margin="12,0">
            <Grid.ColumnDefinitions><ColumnDefinition Width="36"/><ColumnDefinition/><ColumnDefinition Width="38"/></Grid.ColumnDefinitions>
            <Grid Width="32" Height="32" HorizontalAlignment="Left">
                <Image x:Name="PhoneIcon" Width="32" Height="32"/>
                <Border x:Name="Connected" CornerRadius="5.5" BorderThickness="2" Width="11" Height="11" Margin="0,0,1,0" VerticalAlignment="Bottom" HorizontalAlignment="Right"/>
            </Grid>
            <StackPanel Grid.Column="1" VerticalAlignment="Center" Spacing="2">
                <TextBlock x:Name="Phone" FontWeight="SemiBold" TextTrimming="CharacterEllipsis" MaxLines="1"/>
                <TextBlock x:Name="Status" FontSize="12" Opacity="0.82" TextTrimming="CharacterEllipsis" MaxLines="1"/>
            </StackPanel>
            <Image x:Name="DetailSignal" Width="28" Height="16" Grid.Column="2" HorizontalAlignment="Right" Stretch="Fill"/>
        </Grid>
        <Border x:Name="LineCard" Grid.Row="1" Margin="12,0"/>
        <Grid Grid.Row="2">
            <Grid.ColumnDefinitions><ColumnDefinition/><ColumnDefinition/><ColumnDefinition/></Grid.ColumnDefinitions>
            <StackPanel VerticalAlignment="Center"><TextBlock Style="{StaticResource Unit}" Text="本次流量"/><TextBlock x:Name="Total" Style="{StaticResource Value}"/></StackPanel>
            <StackPanel Grid.Column="1" VerticalAlignment="Center"><TextBlock Style="{StaticResource Unit}" Text="上传"/><TextBlock x:Name="Up" Style="{StaticResource Value}"/></StackPanel>
            <StackPanel Grid.Column="2" VerticalAlignment="Center"><TextBlock Style="{StaticResource Unit}" Text="下载"/><TextBlock x:Name="Down" Style="{StaticResource Value}"/></StackPanel>
        </Grid>
    </Grid>
    <Grid Grid.Row="3" Margin="12,2,12,4" MaxHeight="168" VerticalAlignment="Stretch">
        <Grid.RowDefinitions><RowDefinition Height="1.2*"/><RowDefinition/><RowDefinition/></Grid.RowDefinitions>
        <Button x:Name="Automatic" Margin="0,1" AutomationProperties.Name="自动切换，优先使用 Wi-Fi">
            <Grid>
                <Image x:Name="AutoIcon" Style="{StaticResource Glyph}" HorizontalAlignment="Left"/>
                <StackPanel Margin="44,0,32,0" VerticalAlignment="Center">
                    <TextBlock Text="自动切换"/><TextBlock Text="优先使用 Wi-Fi" FontSize="12" Opacity="0.76"/>
                </StackPanel>
                <Image x:Name="AutoCheck" Style="{StaticResource Glyph}" HorizontalAlignment="Right"/>
                <Border x:Name="AutoMark" Height="16" Width="3" HorizontalAlignment="Left" CornerRadius="1.5"/>
            </Grid>
        </Button>
        <Button x:Name="Wifi" Margin="0,1" Grid.Row="1" AutomationProperties.Name="Wi-Fi">
            <Grid>
                <Image x:Name="WifiIcon" Style="{StaticResource Glyph}" HorizontalAlignment="Left"/>
                <TextBlock x:Name="WifiName" Margin="44,0,32,0" VerticalAlignment="Center" Text="Wi-Fi"/>
                <Image x:Name="WifiCheck" Style="{StaticResource Glyph}" HorizontalAlignment="Right"/>
                <Border x:Name="WifiMark" Height="16" Width="3" HorizontalAlignment="Left" CornerRadius="1.5"/>
            </Grid>
        </Button>
        <Button x:Name="Mobile" Margin="0,1" Grid.Row="2" AutomationProperties.Name="使用移动数据">
            <Grid>
                <Image x:Name="MobileIcon" Style="{StaticResource Glyph}" HorizontalAlignment="Left"/>
                <TextBlock Margin="44,0,32,0" VerticalAlignment="Center" Text="移动数据"/>
                <Image x:Name="MobileCheck" Style="{StaticResource Glyph}" HorizontalAlignment="Right"/>
                <Border x:Name="MobileMark" Height="16" Width="3" HorizontalAlignment="Left" CornerRadius="1.5"/>
            </Grid>
        </Button>
    </Grid>
    <Border Grid.Row="4" x:Name="LineBottom"/>
    <Button x:Name="Action" Grid.Row="5" Margin="12,6" Padding="12,0" HorizontalAlignment="Left">
        <TextBlock x:Name="ActionLabel" Text="开始共享"/>
    </Button>
</Grid>)xml";

struct TileMetrics {
    double width = 96, height = 48, radius = 4, font = 12;
    M::Brush background{nullptr}, stroke{nullptr};
};

class TileView {
    Snapshot state;
    Icons art{};
    TileMetrics metrics;
    C::Grid page{nullptr}, host{nullptr}, background{nullptr};
    C::Grid face{nullptr};
    std::function<void(Command)> send;
    Subscriptions events;
    bool hasArt = false;
    Color faceInk{}, detailInk{};
    // Both hit regions use this brush only while hovered. Recolor it in place
    // when the connection or theme changes under a stationary pointer.
    M::SolidColorBrush hoverBrush;

    void request(Command cmd) noexcept {
        try { if (!state.busy() && cmd != Command::Poll) send(cmd); } catch (...) {}
    }
    void switchTile() { request(state.toggle()); }

    void bind(C::Grid const& root, const wchar_t* name, std::function<void()> action) {
        auto button = node<C::Button>(root, name);
        auto token = button.Click([action](auto&&, auto&&) noexcept {
            try { action(); } catch (...) {}
        });
        events.add([button, token]{ button.Click(token); });
    }

    // Only a completed tap activates a half. Do not capture the initial press:
    // the GridView needs that press for mouse and touch rearrangement.
    void half(const wchar_t* area, const wchar_t* button, std::function<void()> action) {
        bind(face, button, action);
        auto region = node<C::Grid>(face, area);
        auto tap = region.Tapped([action](auto&&, X::Input::TappedRoutedEventArgs const& e) noexcept {
            try { e.Handled(true); action(); } catch (...) {}
        });
        events.add([region, tap]{ region.Tapped(tap); });
        auto over = region.PointerEntered([hover=hoverBrush](auto&& sender, auto&&) noexcept {
            try { sender.template as<C::Grid>().Background(hover); } catch (...) {}
        });
        events.add([region, over]{ region.PointerEntered(over); });
        auto leave = region.PointerExited([](auto&& sender, auto&&) noexcept {
            try { sender.template as<C::Grid>().Background(brush({0,0,0,0})); } catch (...) {}
        });
        events.add([region, leave]{ region.PointerExited(leave); });
    }

    void icon(C::Grid const& root, const wchar_t* name, int index, Color color) {
        if (hasArt) paint(node<C::Image>(root,name), 40,40, art.data()+4096+index*1600, color);
    }

    void renderFace(Palette const& p) {
        auto body = node<C::Grid>(face, L"Face");
        bool on = state.active();
        hoverBrush.Color(on ? p.activeHover : p.idleHover);
        auto fg = on ? p.onAccent : p.ink;
        // A same-color outline on the active face leaves an antialiased seam.
        body.BorderThickness(on ? X::Thickness{0,0,0,0} : X::Thickness{1,1,1,1});
        body.Background(!on && metrics.background ? metrics.background : brush(on ? p.accent : p.dim));
        body.BorderBrush(!on && metrics.stroke ? metrics.stroke : brush(on ? p.accent : p.stroke));
        body.Opacity(state.busy() ? .67 : 1);
        node<C::Border>(face,L"Rule").Background(brush(p.stroke));
        node(face,L"Chevron").Foreground(brush(fg));
        node(face,L"Label").Foreground(brush(p.ink));
        faceInk=fg;
        signal(node<C::Image>(face,L"Signal"),state,faceInk);
        auto fallback = node<C::Image>(face,L"IdleIcon");
        fallback.Visibility(visible(!state.hasMask));
        if (!state.hasMask) icon(face,L"IdleIcon",2,fg);
        auto caption = node(face,L"Caption");
        auto subtitle = on ? (*state.phone ? state.phone : L"已连接") :
            state.phase == Phase::Standby ? L"待命" :
            state.phase == Phase::Connecting ? L"正在连接" :
            state.phase == Phase::Busy ? L"正在处理" :
            state.phase == Phase::Pair ? L"待配对" :
            state.phase == Phase::Unavailable ? L"读取中" : L"未连接";
        caption.Text(subtitle);
        caption.Foreground(brush(p.ink));
        Auto::SetName(item, winrt::hstring(L"移动数据，") + subtitle);
        Auto::SetName(node<C::Button>(face,L"SwitchButton"), on ? L"关闭移动数据" :
            state.phase == Phase::Connecting ? L"取消连接" : L"开启移动数据");
    }

    void renderCounters() {
        node(page,L"Total").Text(*state.total ? state.total : L"—");
        node(page,L"Up").Text(*state.upload ? state.upload : L"—");
        node(page,L"Down").Text(*state.download ? state.download : L"—");
    }

    void renderPage(Palette const& p) {
        bool ready = state.ready();
        auto ink = brush(p.ink), accent = brush(p.accent), dim = brush(p.dim);
        background.Background(brush(p.base));
        node<C::Grid>(page,L"Card").Background(dim);
        for (auto name : {L"LineCard",L"LineTop",L"LineBottom"})
            node<C::Border>(page,name).Background(brush(p.stroke));
        node<C::Button>(page,L"Back").Foreground(ink);
        auto dot = node<C::Border>(page,L"Connected");
        dot.Visibility(visible(ready || state.phase == Phase::Connecting));
        dot.BorderBrush(dim);
        dot.Background(brush(ready ? Color{255,92,214,146} : p.ink));
        if (hasArt) paint(node<C::Image>(page,L"PhoneIcon"), 64,64, art.data(),
                          p.dark ? Color{255,174,182,192} : Color{255,96,103,113});
        node(page,L"Phone").Text(*state.phone ? state.phone : L"通信共享");
        node(page,L"Status").Text(state.phase == Phase::Pair ? L"请先配对手机" :
            state.phase == Phase::Off ? L"未连接" : *state.status ? state.status : L"正在读取状态");
        detailInk=p.ink;
        signal(node<C::Image>(page,L"DetailSignal"),state,detailInk);
        renderCounters();
        node(page,L"WifiName").Text(state.wifi == Wifi::Limited ? L"Wi-Fi 连接受限" :
            state.wifi == Wifi::Offline ? L"Wi-Fi 未连接" : L"Wi-Fi");
        constexpr const wchar_t *choices[] = {L"Automatic", L"Wifi", L"Mobile"};
        constexpr const wchar_t *icons[] = {L"AutoIcon", L"WifiIcon", L"MobileIcon"};
        constexpr const wchar_t *checks[] = {L"AutoCheck", L"WifiCheck", L"MobileCheck"};
        constexpr const wchar_t *marks[] = {L"AutoMark", L"WifiMark", L"MobileMark"};
        for (int i = 0; i < 3; ++i) {
            bool selected = ready && state.route == i;
            auto button = node<C::Button>(page,choices[i]);
            bool enabled = ready && (i != 1 || state.wifi == Wifi::Online);
            button.IsEnabled(enabled);
            button.Foreground(selected ? accent : ink);
            button.Background(selected ? dim : brush({0,0,0,0}));
            Auto::SetItemStatus(button, selected ? L"已选择" : L"");
            icon(page,icons[i],i,selected ? p.accent : p.ink);
            node<C::Image>(page,icons[i]).Opacity(enabled ? 1 : .45);
            icon(page,checks[i],3,p.accent);
            node<C::Image>(page,checks[i]).Visibility(visible(selected));
            auto mark = node<C::Border>(page,marks[i]);
            mark.Visibility(visible(selected));
            mark.Background(accent);
        }
        auto action = node<C::Button>(page,L"Action");
        action.IsEnabled(!state.busy());
        action.Foreground(accent);
        node(page,L"ActionLabel").Text(ready ? L"停止共享" : state.phase == Phase::Connecting ? L"取消连接" :
            state.phase == Phase::Pair ? L"配对手机" : L"开始共享");
    }

    void createPage() {
        background = C::Grid();
        page = markup(pageXaml);
        bind(page,L"Back",[this]{ close(true); });
        bind(page,L"Automatic",[this]{ request(Command::Auto); });
        bind(page,L"Wifi",[this]{ request(Command::Wifi); });
        bind(page,L"Mobile",[this]{ request(Command::Phone); });
        bind(page,L"Action",[this]{ request(state.ready() || state.phase == Phase::Connecting ? Command::Stop : Command::Enable); });
        auto back = page.KeyDown([this](auto&&, X::Input::KeyRoutedEventArgs const& e) noexcept {
            try {
                if (e.Key() == winrt::Windows::System::VirtualKey::Escape ||
                    e.Key() == winrt::Windows::System::VirtualKey::GoBack) {
                    e.Handled(true);
                    close(true);
                }
            } catch (...) {}
        });
        events.add([root=page,back]{ root.KeyDown(back); });
    }

public:
    C::GridViewItem item{nullptr};

    // The XAML island may be alive before its paged grid is exposed.
    // Build the two-part control now and size it when the grid is measured.
    static C::GridViewItem createItem() {
        C::GridViewItem control;
        control.Name(L"CommShareMobileData");
        control.Content(markup(faceXaml));
        control.HorizontalContentAlignment(X::HorizontalAlignment::Center);
        control.VerticalContentAlignment(X::VerticalAlignment::Center);
        control.Padding({0,0,0,0});
        return control;
    }

    TileView(C::Grid const& parent, TileMetrics const& size, std::function<void(Command)> command,
             C::GridViewItem prepared)
        : metrics(size), host(parent), send(command), item(prepared ? std::move(prepared) : createItem()) {
        face = item.Content().as<C::Grid>();
        face.Width(size.width);
        auto body = node<C::Grid>(face,L"Face");
        body.Height(size.height);
        body.CornerRadius({size.radius,size.radius,size.radius,size.radius});
        node<C::Grid>(face,L"SwitchArea").CornerRadius({size.radius,0,0,size.radius});
        node<C::Grid>(face,L"MoreArea").CornerRadius({0,size.radius,size.radius,0});
        for (auto label : {L"Label",L"Caption"}) node(face,label).FontSize(size.font);
        half(L"SwitchArea",L"SwitchButton",[this]{ switchTile(); });
        half(L"MoreArea",L"MoreButton",[this]{ open(); });
        auto theme = item.ActualThemeChanged([this](auto&&, auto&&) noexcept {
            try { render(); } catch (...) {}
        });
        events.add([i=item,theme]{ i.ActualThemeChanged(theme); });
        render();
    }

    // GridView clears the Content of a self-container when it is recycled.
    // Its old visual can still be painted even though the next drag reports
    // a null item. Restore just this app's face after reattachment.
    void restoreFace() {
        if (!item.IsLoaded()) return;
        if (item.ContentTemplateSelector()) item.ContentTemplateSelector(nullptr);
        if (item.ContentTemplate()) item.ContentTemplate(nullptr);
        if (!item.Content()) item.Content(face);
    }

    bool expanded() const { return background && background.Parent(); }

    void open() {
        if (expanded()) return;
        if (!host) { request(Command::Open); return; }
        if (!page) createPage();
        C::Grid::SetColumnSpan(background, std::max(1, int(host.ColumnDefinitions().Size())));
        C::Grid::SetRowSpan(background, std::max(1, int(host.RowDefinitions().Size())));
        C::Canvas::SetZIndex(background, 1024);
        renderPage(Palette::read(host));
        if (V::UISettings().AnimationsEnabled() && (!page.Transitions() || !page.Transitions().Size())) {
            M::Animation::EntranceThemeTransition entry;
            entry.FromHorizontalOffset(16);
            entry.FromVerticalOffset(0);
            if (!page.Transitions()) page.Transitions(M::Animation::TransitionCollection());
            page.Transitions().Append(entry);
        }
        host.Children().Append(background);
        background.Children().Append(page);
        auto mode = node<C::Button>(face,L"MoreButton").FocusState();
        node<C::Button>(page,L"Back").Focus(mode==X::FocusState::Keyboard ? mode : X::FocusState::Pointer);
    }

    void close(bool returnFocus = false) {
        if (!host || !page) return;
        uint32_t index;
        if (host.Children().IndexOf(background,index)) host.Children().RemoveAt(index);
        background.Children().Clear();
        if (returnFocus) node<C::Button>(face,L"MoreButton").Focus(X::FocusState::Pointer);
    }

    void render() {
        auto p = Palette::read(host ? static_cast<X::FrameworkElement>(host) : static_cast<X::FrameworkElement>(item));
        renderFace(p);
        if (expanded()) renderPage(p);
    }
    bool needsArt() const { return !hasArt; }
    void setArt(Icons const& icons) { art = icons; hasArt = true; render(); }
    void update(Snapshot const& next) {
        if (std::memcmp(&state,&next,sizeof(next)) == 0) return;
        // Counters and traffic arrows change once a second. They don't affect
        // layout, route selection, theme or any of the other icons.
        bool sameView = state.phase==next.phase && state.wifi==next.wifi &&
            state.route==next.route && state.hasMask==next.hasMask &&
            !wcscmp(state.phone,next.phone) && !wcscmp(state.status,next.status);
        bool repaint = next.hasMask && state.mask!=next.mask;
        bool totals = wcscmp(state.total,next.total) || wcscmp(state.upload,next.upload) ||
            wcscmp(state.download,next.download);
        state = next;
        if (!sameView) { render(); return; }
        if (repaint) signal(node<C::Image>(face,L"Signal"),state,faceInk);
        if (expanded()) {
            if (repaint) signal(node<C::Image>(page,L"DetailSignal"),state,detailInk);
            if (totals) renderCounters();
        }
    }
    ~TileView() {
        events.clear();
        try { close(); } catch (...) {}
    }
};
} // namespace mobile
