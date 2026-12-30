#pragma once
#include <d2d1.h>
#include <dwrite.h>
#include <wincodec.h>
#include <map>
#include <string_view>

namespace usage {
using Rect = D2D1_RECT_F;
using Color = UINT32;
inline Rect box(float x,float y,float w,float h) { return {x,y,x+w,y+h}; }
inline float width(Rect r) { return r.right-r.left; }
inline float height(Rect r) { return r.bottom-r.top; }
inline bool inside(Rect r,float x,float y) {
    return x >= r.left && x < r.right && y >= r.top && y < r.bottom;
}
constexpr Color background=0x15181e, panel=0x20242d, track=0x353c49, rule=0x303744;
constexpr Color white=0xeff3fa, muted=0xa6b3c6, cyan=0x74dbce, blue=0x88befb;
constexpr Color purple=0xc492e8, green=0xb4d694, amber=0xf4c387, hover=0x303c4d;
constexpr auto left=DWRITE_TEXT_ALIGNMENT_LEADING, right=DWRITE_TEXT_ALIGNMENT_TRAILING,
               center=DWRITE_TEXT_ALIGNMENT_CENTER;
using winrt::com_ptr;
using winrt::check_hresult;
using winrt::check_bool;

class Canvas {
    com_ptr<ID2D1Factory> factory;
    com_ptr<IDWriteFactory> fonts;
    com_ptr<ID2D1DCRenderTarget> draw;
    com_ptr<ID2D1SolidColorBrush> brush;
    std::map<int, com_ptr<IDWriteTextFormat>> formats;
    HDC dc = nullptr;
    HBITMAP bitmap = nullptr;
    HGDIOBJ old = nullptr;
    BYTE* buffer = nullptr;
    int w=0, h=0;
    ID2D1SolidColorBrush* paint(Color c) {
        brush->SetColor(D2D1::ColorF(c));
        return brush.get();
    }
    void releaseBitmap() {
        if (old) SelectObject(dc,old);
        if (bitmap) DeleteObject(bitmap);
        old=nullptr;
        bitmap=nullptr;
    }
public:
    Canvas() {
        check_hresult(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, factory.put()));
        check_hresult(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED,__uuidof(IDWriteFactory),
            reinterpret_cast<IUnknown**>(fonts.put())));
        dc = winrt::check_pointer(CreateCompatibleDC(nullptr));
    }
    ~Canvas() { releaseBitmap(); DeleteDC(dc); }
    HDC surface() const { return dc; }

    void begin(int x,int y,float dpi) {
        if (!draw) {
            auto props = D2D1::RenderTargetProperties(D2D1_RENDER_TARGET_TYPE_DEFAULT,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM,D2D1_ALPHA_MODE_IGNORE));
            check_hresult(factory->CreateDCRenderTarget(&props,draw.put()));
            check_hresult(draw->CreateSolidColorBrush(D2D1::ColorF(0u),brush.put()));
            draw->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE_CLEARTYPE);
        }
        if (w != x || h != y) {
            releaseBitmap();
            BITMAPINFO info{};
            auto& hdr=info.bmiHeader;
            hdr.biSize=sizeof(hdr); hdr.biWidth=x; hdr.biHeight=-y;
            hdr.biPlanes=1; hdr.biBitCount=32; hdr.biCompression=BI_RGB;
            bitmap=winrt::check_pointer(CreateDIBSection(dc,&info,DIB_RGB_COLORS,
                reinterpret_cast<void**>(&buffer),nullptr,0));
            old=SelectObject(dc,bitmap);
            w=x; h=y;
        }
        RECT area{0,0,w,h};
        check_hresult(draw->BindDC(dc,&area));
        draw->SetDpi(dpi,dpi);
        draw->BeginDraw();
        draw->Clear(D2D1::ColorF(background));
    }
    bool end() {
        auto hr=draw->EndDraw();
        if (hr==D2DERR_RECREATE_TARGET) {
            brush=nullptr; draw=nullptr;
            return false;
        }
        check_hresult(hr);
        return true;
    }
    void clip(Rect r) { draw->PushAxisAlignedClip(r,D2D1_ANTIALIAS_MODE_ALIASED); }
    void unclip() { draw->PopAxisAlignedClip(); }
    void fill(Rect r,Color c,float radius=0) {
        if(width(r)<=0 || height(r)<=0) return;
        if (radius>0) draw->FillRoundedRectangle(D2D1::RoundedRect(r,radius,radius),paint(c));
        else draw->FillRectangle(r,paint(c));
    }
    void text(Rect r,std::wstring_view value, Color c=white, int size=13,
              DWRITE_TEXT_ALIGNMENT align=left, bool bold=false, bool numeric=false) {
        if (value.empty() || width(r)<=0 || height(r)<=0 || r.bottom<0 || r.top>h) return;
        auto& font=formats[size*4 + bold*2 + numeric];
        if (!font) {
            check_hresult(fonts->CreateTextFormat(numeric ? L"Segoe UI" : L"Microsoft YaHei UI",
                nullptr, bold ? DWRITE_FONT_WEIGHT_SEMI_BOLD : DWRITE_FONT_WEIGHT_NORMAL,
                DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH_NORMAL, static_cast<float>(size),
                L"zh-CN",font.put()));
            font->SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT_CENTER);
            font->SetWordWrapping(DWRITE_WORD_WRAPPING_NO_WRAP);
            DWRITE_TRIMMING trim{DWRITE_TRIMMING_GRANULARITY_CHARACTER,0,0};
            com_ptr<IDWriteInlineObject> ellipsis;
            check_hresult(fonts->CreateEllipsisTrimmingSign(font.get(),ellipsis.put()));
            font->SetTrimming(&trim,ellipsis.get());
        }
        font->SetTextAlignment(align);
        draw->DrawText(value.data(),static_cast<UINT32>(value.size()),font.get(),r,paint(c),
                       D2D1_DRAW_TEXT_OPTIONS_CLIP);
    }
    void save(const Text& path) {
        GdiFlush();
        com_ptr<IWICImagingFactory> wic = winrt::create_instance<IWICImagingFactory>(CLSID_WICImagingFactory);
        com_ptr<IWICStream> file;
        check_hresult(wic->CreateStream(file.put()));
        check_hresult(file->InitializeFromFilename(path.c_str(),GENERIC_WRITE));
        com_ptr<IWICBitmapEncoder> encoder;
        check_hresult(wic->CreateEncoder(GUID_ContainerFormatPng,nullptr,encoder.put()));
        check_hresult(encoder->Initialize(file.get(),WICBitmapEncoderNoCache));
        com_ptr<IWICBitmapFrameEncode> frame;
        check_hresult(encoder->CreateNewFrame(frame.put(),nullptr));
        check_hresult(frame->Initialize(nullptr));
        check_hresult(frame->SetSize(w,h));
        auto format=GUID_WICPixelFormat32bppBGRA;
        check_hresult(frame->SetPixelFormat(&format));
        for(int i=3;i<w*h*4;i+=4) buffer[i]=255;
        check_hresult(frame->WritePixels(h,w*4,w*h*4,buffer));
        check_hresult(frame->Commit());
        check_hresult(encoder->Commit());
    }
};
}
