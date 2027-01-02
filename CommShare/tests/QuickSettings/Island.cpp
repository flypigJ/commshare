// Runs the production XAML and reorder logic without a shell extension,
// Bluetooth, admin rights, or an internet connection.
#include "TileGrid.h"
#include <winrt/Windows.UI.Xaml.Hosting.h>
#include <winrt/Windows.UI.Xaml.Automation.Peers.h>
#include <winrt/Windows.UI.Xaml.Automation.Provider.h>
#include <windows.ui.xaml.hosting.desktopwindowxamlsource.h>
#include <fstream>
#include <filesystem>
#include <iostream>

using namespace mobile;
namespace fs = std::filesystem;
static fs::path samples;
static void require(bool ok, const char* message) { if (!ok) throw std::runtime_error(message); }
static void pump(int ms) {
    auto until = GetTickCount64()+ms;
    do {
        MSG msg;
        while (PeekMessageW(&msg,nullptr,0,0,PM_REMOVE)) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        MsgWaitForMultipleObjects(0,nullptr,FALSE,5,QS_ALLINPUT);
    } while (GetTickCount64()<until);
}
template<class T> static T get(const char* path) {
    std::ifstream f(samples/path,std::ios::binary);
    T value{};
    require(bool(f.read(reinterpret_cast<char*>(&value),sizeof(value))),"read sample");
    return value;
}
template<typename Op> static void finish(Op const& op) {
    auto end = GetTickCount64()+4000;
    while (op.Status() == F::AsyncStatus::Started && GetTickCount64() < end) pump(5);
    require(op.Status()!=F::AsyncStatus::Started,"render timeout");
}
static void capture(C::Grid const& target, const char* name) {
    pump(440);
    M::Imaging::RenderTargetBitmap bitmap;
    auto rendered = bitmap.RenderAsync(target);
    finish(rendered);
    rendered.GetResults();
    auto op = bitmap.GetPixelsAsync();
    finish(op);
    auto pixels = op.GetResults();
    if (named(target,L"CommShareMobileDataPage")) {
        // Sample the empty top margin after composition, including the layer
        // behind the animated page. A fixed dark foreground layer hid light mode.
        auto base=Palette::read(target).base;
        auto pixel=pixels.data()+4*(8*bitmap.PixelWidth()+8);
        require(pixel[0]==base.B && pixel[1]==base.G && pixel[2]==base.R && pixel[3]==255,
            "composited detail background differs from the system theme");
    }
    BITMAPFILEHEADER file{};
    BITMAPINFOHEADER info{};
    info.biSize=sizeof(info);
    info.biWidth=bitmap.PixelWidth();
    info.biHeight=-bitmap.PixelHeight();
    info.biPlanes=1;
    info.biBitCount=32;
    file.bfType=0x4D42;
    file.bfOffBits=sizeof(file)+sizeof(info);
    file.bfSize=file.bfOffBits+pixels.Length();
    std::ofstream out(samples/name,std::ios::binary);
    out.write(reinterpret_cast<char*>(&file),sizeof(file));
    out.write(reinterpret_cast<char*>(&info),sizeof(info));
    out.write(reinterpret_cast<char*>(pixels.data()),pixels.Length());
    require(out.good() && info.biWidth > 300,"capture");
}
static void invokeButton(X::DependencyObject const& parent, const wchar_t* name) {
    auto button = named(parent,name).as<C::Button>();
    auto peer = X::Automation::Peers::FrameworkElementAutomationPeer::CreatePeerForElement(button);
    require(peer && button.IsEnabled(),"button unavailable");
    peer.GetPattern(X::Automation::Peers::PatternInterface::Invoke).as<X::Automation::Provider::IInvokeProvider>().Invoke();
    pump(90);
}

static void test(C::Grid const& root, C::GridViewItem const& startupItem) {
    auto grid = node<C::GridView>(root,L"TestGrid");
    auto source = winrt::single_threaded_observable_vector<Object>();
    for (auto label : {L"Wi-Fi",L"Bluetooth",L"Live captions",L"Hotspot",L"Sharing",L"Cast"})
        source.Append(winrt::box_value(winrt::hstring(label)));
    grid.ItemsSource(source);
    pump(200);
    auto checkHover = [&](bool dark) {
        if (V::AccessibilitySettings().HighContrast()) return;
        auto palette = Palette::read(root);
        auto expected = V::UISettings().GetColorValue(dark ? V::UIColorType::AccentLight3 : V::UIColorType::Accent);
        require(palette.dark == dark && palette.activeHover == expected, "active hover must use the lighter accent");
    };
    checkHover(true);
    auto art = get<Icons>("icons.bin");
    auto phone = get<Snapshot>("mobile.bin");
    require(phone.valid() && phone.active(),"protocol");
    auto bad = phone;
    bad.phone[63]=L'x';
    require(!bad.valid(),"unterminated label");
    int position = 2;
    Command last = Command::Poll;
    auto install = [&](Snapshot const& initial, C::GridViewItem const& prepared){
        auto tiles = std::make_unique<TileGrid>(grid,root,position,[&](uint32_t next){ position=next; },
            [&](Command command){ last=command; },prepared);
        tiles->attach();
        require(tiles->view().needsArt(),"a new grid needs its own app artwork");
        tiles->view().setArt(art);
        tiles->view().update(initial);
        require(!tiles->view().needsArt(),"artwork requested twice");
        pump(150);
        return tiles;
    };
    auto pair = get<Snapshot>("pair.bin");
    require(pair.valid() && pair.phase==Phase::Pair && grid.IsLoaded(),"unpaired startup");
    auto tiles = install(pair,startupItem);
    auto& view = tiles->view();
    auto rows = grid.ItemsSource().as<Items>();
    require(tiles->count()==7 && rows.GetAt(2)==view.item && grid.ContainerFromIndex(2)==view.item,"container");
    require(view.item==startupItem && named(view.item,L"Caption").as<C::TextBlock>().Text()==L"待配对","startup item");
    invokeButton(view.item,L"SwitchButton");
    require(last==Command::Enable,"unpaired tile must request pairing");
    view.update(get<Snapshot>("off.bin"));
    tiles->refresh(true);
    require(rows.Size()==7 && rows.GetAt(2)==view.item &&
        named(view.item,L"Caption").as<C::TextBlock>().Text()==L"未连接","duplicate or missing idle tile");
    view.update(phone);
    require(pageCount(7,6,1)==2 && pageCount(6,6,1)==1 && pageCount(7,0,1)==1,"pagination");
    capture(root,"grid.bmp");
    invokeButton(view.item,L"SwitchButton");
    require(last==Command::Disable,"switch");
    invokeButton(view.item,L"MoreButton");
    require(view.expanded(),"open details");
    require(named(root,L"Back") && !named(root,L"Toggle") && !named(root,L"Track") && !named(root,L"Knob"),
        "the detail header must only offer Back");
    capture(root,"details.bmp");
    auto icon = named(root,L"PhoneIcon").as<C::Image>();
    auto originalIcon = icon.Source();
    auto radio = named(root,L"DetailSignal").as<C::Image>();
    auto bitmap = radio.Source().as<M::Imaging::WriteableBitmap>();
    auto counter = phone;
    counter.total[0] = L'9';
    view.update(counter);
    require(named(root,L"Total").as<C::TextBlock>().Text()==counter.total &&
        icon.Source()==originalIcon && radio.Source()==bitmap, "traffic update replaced the phone or signal bitmap");
    auto pixels = bitmap.PixelBuffer();
    std::vector<BYTE> initial(pixels.data(),pixels.data()+pixels.Length());
    view.update(get<Snapshot>("download.bin"));
    require(icon.Source()==originalIcon && radio.Source()==bitmap &&
        !std::equal(initial.begin(),initial.end(),pixels.data()), "signal update did not reuse and repaint its bitmap");
    view.update(phone);
    invokeButton(root,L"Automatic"); require(last==Command::Auto,"auto");
    invokeButton(root,L"Wifi"); require(last==Command::Wifi,"wifi");
    view.update(get<Snapshot>("wifi.bin"));
    invokeButton(root,L"Mobile"); require(last==Command::Phone,"mobile");
    invokeButton(root,L"Action"); require(last==Command::Stop,"stop");
    view.update(get<Snapshot>("off.bin"));
    require(!named(root,L"Toggle") && named(root,L"ActionLabel").as<C::TextBlock>().Text()==L"开始共享",
        "idle page must offer the footer action without a second switch");
    invokeButton(root,L"Action"); require(last==Command::Enable,"enable from footer");
    capture(root,"idle.bmp");
    view.update(get<Snapshot>("download.bin"));
    root.RequestedTheme(X::ElementTheme::Light);
    root.Background(brush({255,248,248,248}));
    view.render();
    capture(root,"light.bmp");
    checkHover(false);
    invokeButton(root,L"Back"); require(!view.expanded(),"back");
    auto move = [&](uint32_t from,uint32_t to) {
        auto row=rows.GetAt(from); rows.RemoveAt(from); rows.InsertAt(to,row); pump(120);
        tiles->refresh(false); pump(40);
    };
    auto old = read(source);
    move(2,5);
    require(position == 5 && read(source)==old,"custom move modified shell order");
    grid.UpdateLayout();
    capture(root,"moved.bmp");
    require(view.item.Content() && !view.item.ContentTemplate() &&
        named(view.item,L"SwitchButton"),"face lost after drag");
    last=Command::Poll;
    invokeButton(view.item,L"SwitchButton"); require(last==Command::Disable,"switch after drag");
    invokeButton(view.item,L"MoreButton"); require(view.expanded(),"details after drag");
    invokeButton(root,L"Back"); require(!view.expanded(),"back after drag");
    move(5,2);
    require(position==2 && view.item.Content() && read(source)==old,"return drag");
    move(2,5);
    move(0,6);
    require(source.GetAt(5)==old[0] && position==4 && rows.GetAt(4)==view.item,"system reorder");
    source.RemoveAt(0);
    tiles->refresh(false);
    require(rows.Size()==6 && rows.GetAt(4)==view.item,"external resync");
    tiles.reset();
    require(grid.ItemsSource()==source,"restore original");
    tiles=install(phone,nullptr);
    require(grid.ItemsSource().as<Items>().GetAt(4)==tiles->view().item,"remember position");
    invokeButton(tiles->view().item,L"MoreButton");
    for (auto name : {L"PhoneIcon",L"AutoIcon",L"WifiIcon",L"MobileIcon"})
        require(bool(named(root,name).as<C::Image>().Source()),"detail icon missing after grid recreation");
    tiles.reset();
    std::cout<<"PASS XAML, actions, page, frame, order, external change, detach and restore\n";
}

int wmain(int argc, wchar_t** argv) {
    try {
        if (argc!=2) return 2;
        samples=argv[1];
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        auto runtime=X::Hosting::WindowsXamlManager::InitializeForCurrentThread();
        HWND window=CreateWindowExW(WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE,L"Static",L"CommShare XAML test",
            WS_POPUP,0,0,720,772,nullptr,nullptr,GetModuleHandle(nullptr),nullptr);
        require(window,"window");
        X::Hosting::DesktopWindowXamlSource island;
        auto api=island.as<IDesktopWindowXamlSourceNative>();
        winrt::check_hresult(api->AttachToWindow(window));
        HWND child=nullptr;
        winrt::check_hresult(api->get_WindowHandle(&child));
        int width=MulDiv(360,GetDpiForWindow(window),96), height=MulDiv(386,GetDpiForWindow(window),96);
        SetWindowPos(window,nullptr,0,0,width,height,SWP_NOMOVE|SWP_NOACTIVATE|SWP_NOZORDER);
        SetWindowPos(child,nullptr,0,0,width,height,SWP_SHOWWINDOW|SWP_NOACTIVATE|SWP_NOZORDER);
        auto startupItem=TileView::createItem();
        require(!startupItem.Parent() && startupItem.Name()==L"CommShareMobileData" &&
            startupItem.Content().as<C::Grid>().FindName(L"SwitchButton"),"tile before first layout");
        auto root=markup(LR"xml(
<Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Background="#252525" RequestedTheme="Dark">
    <GridView x:Name="TestGrid" Height="192" VerticalAlignment="Top" Width="324" Margin="0,16,0,0"
              SelectionMode="None" ShowsScrollingPlaceholders="False" CanReorderItems="True" CanDragItems="True" AllowDrop="True">
        <GridView.ItemContainerTransitions><TransitionCollection/></GridView.ItemContainerTransitions>
        <GridView.ItemsPanel><ItemsPanelTemplate><ItemsWrapGrid Orientation="Horizontal" MaximumRowsOrColumns="3" ItemWidth="108" ItemHeight="96"/></ItemsPanelTemplate></GridView.ItemsPanel>
        <GridView.ItemTemplate><DataTemplate>
            <StackPanel Width="96" Height="88"><Border Height="48" CornerRadius="4" Background="#323232"/>
                <TextBlock Text="{Binding}" Margin="0,8,0,0" FontSize="12" TextAlignment="Center"/></StackPanel>
        </DataTemplate></GridView.ItemTemplate>
    </GridView>
</Grid>)xml");
        island.Content(root);
        test(root,startupItem);
        island.Content(nullptr);
        island.Close();
        DestroyWindow(window);
        runtime.Close();
        pump(40);
        return 0;
    } catch(winrt::hresult_error const& e) {
        std::cerr<<"HRESULT "<<std::hex<<unsigned(e.code())<<" "<<winrt::to_string(e.message())<<std::endl;
    } catch(std::exception const& e) { std::cerr<<"ERROR "<<e.what()<<std::endl; }
    return 1;
}
