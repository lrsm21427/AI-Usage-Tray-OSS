#define UNICODE
#define _UNICODE
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <windowsx.h>
#include <shellapi.h>
#include <dwmapi.h>
#include <stdexcept>
#include <utility>
#include "snapshot.h"
#include "canvas.h"
#include "engine.h"
#include "dashboard.h"

#pragma comment(lib,"user32")
#pragma comment(lib,"gdi32")
#pragma comment(lib,"dwmapi")
#pragma comment(lib,"windowsapp")
#pragma comment(lib,"shell32")
#pragma comment(lib,"d2d1")
#pragma comment(lib,"dwrite")
#pragma comment(lib,"ole32")
#pragma comment(lib,"windowscodecs")

namespace usage {
constexpr auto windowClass=L"AIUsageTray.NativeUI.v1";
constexpr UINT showEvent=WM_APP+2, trayEvent=WM_APP+3;
constexpr int openCommand=11, refreshCommand=12, quitCommand=13;
const UINT taskbarReady=RegisterWindowMessageW(L"TaskbarCreated");

class Application {
    HWND hwnd{};
    HICON icon{};
    Canvas canvas;
    Engine engine;
    View view;
    bool smoke=false, trayVisible=false, dragging=false;
    Text capture, route;
    ULONGLONG lastRefresh=0;
    float dragStart{}, dragOffset{};
    float scale() const { return float(GetDpiForWindow(hwnd))/96; }
    void tray(bool remove=false) {
        if (smoke) return;
        NOTIFYICONDATAW n{};
        n.cbSize=sizeof(n); n.hWnd=hwnd; n.uID=1;
        n.uFlags=NIF_ICON|NIF_MESSAGE|NIF_TIP;
        n.hIcon=icon; n.uCallbackMessage=trayEvent;
        Text tip=L"AI Usage Tray";
        if (view.data) {
            tip+=L"\n今日 "+count(view.data->today.total)+L" Token  ·  "+view.data->today.cost;
            for(auto& l:view.data->limits) tip+=L"\n"+l.name+L" 剩余 "+pct(l.remaining/100);
        } else if (!view.message.empty()) tip+=L"\n"+view.message;
        wcsncpy_s(n.szTip,tip.c_str(),_TRUNCATE);
        if (remove) {
            Shell_NotifyIconW(NIM_DELETE,&n);
            trayVisible=false;
        } else if (!trayVisible || !Shell_NotifyIconW(NIM_MODIFY,&n))
            trayVisible=Shell_NotifyIconW(NIM_ADD,&n)!=FALSE;
    }
    void redraw() { InvalidateRect(hwnd,nullptr,FALSE); }
    void show() {
        ShowWindow(hwnd,IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
        SetForegroundWindow(hwnd);
        redraw();
    }
    void render() {
        RECT rc{};
        GetClientRect(hwnd,&rc);
        if (!rc.right || !rc.bottom) return;
        float dpi=scale();
        int retries=1;
        do {
            canvas.begin(rc.right,rc.bottom,96*dpi);
            Dashboard(canvas,view,rc.right/dpi,rc.bottom/dpi).draw();
            if(canvas.end()) break;
            if(!retries--) throw std::runtime_error("Direct2D device");
        } while(true);
        DrawIconEx(canvas.surface(),int(18*dpi),int(16*dpi),icon,int(30*dpi),int(30*dpi),
                   0,nullptr,DI_NORMAL);
    }
    void refresh() {
        auto tick=GetTickCount64();
        if(lastRefresh && tick-lastRefresh<1000) return;
        lastRefresh=tick;
        view.message.clear();
        view.busy=true;
        try { engine.refresh(hwnd); }
        catch (...) {
            view.message=L"无法启动统计引擎，请检查同目录的 UsageEngine.exe";
            view.busy=false;
            if(smoke) PostQuitMessage(2);
        }
        redraw();
    }
    void onFrame() {
        auto update=engine.take();
        if (!update.snapshot && update.error.empty()) return;
        view.busy=false;
        view.message=std::move(update.error);
        if (update.snapshot) {
            view.data=std::move(update.snapshot);
            if (!view.selected.empty() && !view.session()) {
                view.selected.clear();
                if(view.page==Page::Detail) view.go(Page::Home);
            }
        }
        if (smoke) {
            if (!view.data || (route==L"detail" && view.data->sessions.empty())) {
                PostQuitMessage(3);
                return;
            }
            if (route==L"detail") view.open(0);
            if (route==L"providers") view.go(Page::Providers);
            if (route==L"week") view.range=7;
            if (route==L"year") view.range=365;
            render();
            if (!capture.empty()) canvas.save(capture);
            PostQuitMessage(0);
            return;
        }
        tray();
        redraw();
    }
    void activate(Hit hit) {
        switch(hit.action) {
        case Action::Home: view.go(Page::Home); break;
        case Action::Detail: view.go(Page::Detail); break;
        case Action::Providers: view.go(Page::Providers); break;
        case Action::Refresh: refresh(); break;
        case Action::Session: view.open(hit.index); break;
        case Action::Period: view.period=hit.index; break;
        case Action::Range: view.range=hit.index; break;
        case Action::Thumb:
            SetCapture(hwnd);
            dragging=true; dragStart=view.my; dragOffset=view.offset();
            break;
        default: return;
        }
        redraw();
    }
    void menu() {
        auto popup=CreatePopupMenu();
        AppendMenuW(popup,MF_STRING,openCommand,L"打开用量监控");
        AppendMenuW(popup,MF_STRING,refreshCommand,L"立即刷新");
        AppendMenuW(popup,MF_SEPARATOR,0,nullptr);
        AppendMenuW(popup,MF_STRING,quitCommand,L"退出");
        SetMenuDefaultItem(popup,openCommand,FALSE);
        POINT p{}; GetCursorPos(&p);
        SetForegroundWindow(hwnd);
        auto command=TrackPopupMenu(popup,TPM_RIGHTBUTTON|TPM_RETURNCMD,p.x,p.y,0,hwnd,nullptr);
        DestroyMenu(popup);
        PostMessageW(hwnd,WM_NULL,0,0);
        if(command==openCommand)show();
        if(command==refreshCommand)refresh();
        if(command==quitCommand)DestroyWindow(hwnd);
    }
    LRESULT event(UINT message,WPARAM w,LPARAM l) {
        if (taskbarReady && message==taskbarReady) {
            trayVisible=false; tray(); return 0;
        }
        switch(message) {
        case WM_DESTROY:
            tray(true); PostQuitMessage(0); return 0;
        case WM_CLOSE:
            if(trayVisible) ShowWindow(hwnd,SW_HIDE);
            else DestroyWindow(hwnd);
            return 0;
        case WM_TIMER:
            if (smoke) PostQuitMessage(4);
            return 0;
        case WM_ERASEBKGND: return 1;
        case WM_PAINT: {
            PAINTSTRUCT ps{};
            BeginPaint(hwnd,&ps);
            if(!IsIconic(hwnd)) {
                render();
                BitBlt(ps.hdc,ps.rcPaint.left,ps.rcPaint.top,ps.rcPaint.right-ps.rcPaint.left,
                    ps.rcPaint.bottom-ps.rcPaint.top,canvas.surface(),ps.rcPaint.left,ps.rcPaint.top,SRCCOPY);
            }
            EndPaint(hwnd,&ps);
            return 0;
        }
        case WM_DPICHANGED: {
            auto r=reinterpret_cast<RECT*>(l);
            SetWindowPos(hwnd,nullptr,r->left,r->top,r->right-r->left,r->bottom-r->top,
                SWP_NOZORDER|SWP_NOACTIVATE);
            return 0;
        }
        case WM_GETMINMAXINFO:
            reinterpret_cast<MINMAXINFO*>(l)->ptMinTrackSize={LONG(720*scale()),LONG(470*scale())};
            return 0;
        case WM_SIZE: redraw(); return 0;
        case WM_SETCURSOR:
            if(LOWORD(l)==HTCLIENT) {
                POINT pt{};
                GetCursorPos(&pt);
                ScreenToClient(hwnd,&pt);
                auto a=view.hit(pt.x/scale(),pt.y/scale()).action;
                SetCursor(LoadCursorW(nullptr,a==Action::None || a==Action::Tip ? IDC_ARROW : IDC_HAND));
                return TRUE;
            }
            break;
        case WM_MOUSELEAVE:
            view.mx=view.my=-1; redraw(); return 0;
        case WM_MOUSEMOVE: {
            if(view.mx<0) {
                TRACKMOUSEEVENT tracking{sizeof(tracking),TME_LEAVE,hwnd,0};
                TrackMouseEvent(&tracking);
            }
            view.mx=GET_X_LPARAM(l)/scale(); view.my=GET_Y_LPARAM(l)/scale();
            if (dragging && view.thumbTravel>0)
                view.offset()=std::clamp(dragOffset+(view.my-dragStart)*view.maxScroll/view.thumbTravel,
                                         0.f,view.maxScroll);
            redraw(); return 0;
        }
        case WM_LBUTTONDOWN:
            view.mx=GET_X_LPARAM(l)/scale(); view.my=GET_Y_LPARAM(l)/scale();
            activate(view.hit(view.mx,view.my)); return 0;
        case WM_LBUTTONUP:
            if (dragging) ReleaseCapture();
            return 0;
        case WM_CAPTURECHANGED:
            dragging=false; return 0;
        case WM_MOUSEWHEEL:
            view.move(-GET_WHEEL_DELTA_WPARAM(w)*.75f); redraw(); return 0;
        case WM_KEYDOWN:
            switch(w) {
            case VK_F5: refresh(); break;
            case VK_TAB:
                if (view.page==Page::Home) view.go(Page::Providers);
                else if (view.page==Page::Providers && view.session()) view.go(Page::Detail);
                else view.go(Page::Home);
                break;
            case VK_ESCAPE: view.go(Page::Home); break;
            case VK_HOME: view.offset()=0; break;
            case VK_END: view.offset()=view.maxScroll; break;
            case VK_DOWN: view.move(38); break;
            case VK_UP: view.move(-38); break;
            case VK_NEXT: view.move(330); break;
            case VK_PRIOR: view.move(-330); break;
            default: break;
            }
            redraw(); return 0;
        case engineEvent: onFrame(); return 0;
        case showEvent: show(); return 0;
        case trayEvent:
            if(l==WM_LBUTTONUP)show();
            else if(l==WM_RBUTTONUP)menu();
            return 0;
        }
        return DefWindowProcW(hwnd,message,w,l);
    }
    static LRESULT CALLBACK proc(HWND window,UINT message,WPARAM w,LPARAM l) noexcept {
        auto* app=reinterpret_cast<Application*>(GetWindowLongPtrW(window,GWLP_USERDATA));
        if(message==WM_NCCREATE) {
            app=static_cast<Application*>(reinterpret_cast<CREATESTRUCTW*>(l)->lpCreateParams);
            app->hwnd=window;
            SetWindowLongPtrW(window,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(app));
        }
        if(!app)return DefWindowProcW(window,message,w,l);
        try { return app->event(message,w,l); }
        catch (...) { PostQuitMessage(5); return 0; }
    }
public:
    int run(HINSTANCE instance,int argc,wchar_t** argv) {
        smoke=argc>1 && Text(argv[1])==L"--smoke-test";
        bool hidden=argc>1 && Text(argv[1])==L"--tray";
        if (smoke) {
            if(argc>2) capture=argv[2];
            if(argc>3) route=argv[3];
        } else if(HWND prior=FindWindowW(windowClass,nullptr)) {
            PostMessageW(prior,showEvent,0,0); return 0;
        }
        icon=LoadIconW(instance,MAKEINTRESOURCEW(1));
        WNDCLASSW cls{};
        cls.hInstance=instance; cls.hIcon=icon; cls.lpfnWndProc=proc;
        cls.lpszClassName=smoke ? L"AIUsageTray.TestWindow" : windowClass;
        cls.hCursor=LoadCursorW(nullptr,IDC_ARROW);
        check_bool(RegisterClassW(&cls));
        RECT area{}; SystemParametersInfoW(SPI_GETWORKAREA,0,&area,0);
        float dpi=GetDpiForSystem()/96.f;
        int w=std::min(int(1096*dpi),int(area.right-area.left)-24);
        int h=std::min(int(852*dpi),int(area.bottom-area.top)-28);
        winrt::check_pointer(CreateWindowExW(0,cls.lpszClassName,L"AI Usage Tray · 用量监控",WS_OVERLAPPEDWINDOW,
            (area.left+area.right-w)/2,(area.top+area.bottom-h)/2,w,h,nullptr,nullptr,instance,this));
        BOOL dark=TRUE;
        DwmSetWindowAttribute(hwnd,20,&dark,sizeof(dark));
        if (smoke) SetTimer(hwnd,1,60000,nullptr);
        else { tray(); if(!hidden || !trayVisible) show(); }
        refresh();
        MSG msg{};
        while(GetMessageW(&msg,nullptr,0,0)>0) {
            TranslateMessage(&msg); DispatchMessageW(&msg);
        }
        if (IsWindow(hwnd)) DestroyWindow(hwnd);
        return static_cast<int>(msg.wParam);
    }
};
}

int WINAPI wWinMain(HINSTANCE instance,HINSTANCE,PWSTR,int) {
    try {
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        int argc{};
        auto argv=CommandLineToArgvW(GetCommandLineW(),&argc);
        int result=usage::Application().run(instance,argc,argv);
        LocalFree(argv);
        winrt::uninit_apartment();
        return result;
    } catch (...) {
        return 1;
    }
}
