// Обработчик эскизов PDF для Проводника Windows.
//
// Как это работает. Проводник создаёт объект по CLSID, отдаёт ему файл через
// IInitializeWithStream и просит картинку через IThumbnailProvider. Мы отдаём
// поток MuPDF, рисуем ПЕРВУЮ страницу в DIB нужного размера и возвращаем
// HBITMAP. Движок тот же, что у самой программы, — эскиз совпадает с тем, что
// человек увидит, открыв файл.
//
// Зачем нативный код. Эскизы строятся на каждую папку с документами и по
// нескольку десятков разом. Среда .NET здесь означала бы запуск рантайма на
// эту работу, поэтому тут чистый C++ без зависимостей, кроме самого MuPDF.
//
// Почему объявлен свой AppID с DllSurrogate. Оболочка строит эскизы НЕ внутри
// explorer.exe, а в отдельном dllhost.exe — падение обработчика на битом файле
// не должно ронять рабочий стол. Без записи AppID изолированная активация
// заканчивается REGDB_E_CLASSNOTREG, и Проводник молча показывает значок: так
// и было при первой проверке. Вариант «попросить оболочку грузить нас внутри
// себя» (DisableProcessIsolation) снял бы ту же ошибку, но ценой затаскивания
// разбора чужих PDF прямо в Проводник — цена несоразмерная.
//
// MuPDF подключается через LoadLibrary/GetProcAddress из mupdfcpp64.dll,
// которую программа и так поставляет для своего движка; заголовков и .lib в
// поставке нет, а нужных функций семнадцать. Эта библиотека — обёртка C++ над
// MuPDF: её функции mupdf::ll_fz_* — те же функции C, только контекст обёртка
// держит сама (свой на каждый поток), а ошибки MuPDF приходят исключениями
// C++. Экспортированы они под декорированными именами MSVC — их и ищем.
// Поменяется подпись в новой версии — функция не найдётся, и обработчик
// аккуратно откажет (Проводник покажет значок), а не упадёт; так же — без
// библиотеки рядом.

#include <windows.h>
#include <shlwapi.h>
#include <shlobj.h>      // SHChangeNotify: без него оповещение оболочки не собирается
#include <thumbcache.h>
#include <propsys.h>
#include <new>

#pragma comment(lib, "shlwapi.lib")

// {BA3A32DD-59A9-44FF-B7F2-FCF184469E12}
static const CLSID CLSID_NexusPdfThumbProvider =
    { 0xba3a32dd, 0x59a9, 0x44ff, { 0xb7, 0xf2, 0xfc, 0xf1, 0x84, 0x46, 0x9e, 0x12 } };

static const wchar_t* kFriendlyName = L"NexusPDF Thumbnail Handler";

static HINSTANCE g_hInst = nullptr;
static LONG g_refModule = 0;

// ----------------------------------------------------------------- MuPDF ---

// Только то, что нужно знать о типах MuPDF: указатели непрозрачны, а две
// структуры передаются по значению и должны совпадать с fitz/geometry.h.
struct fz_context;
struct fz_document;
struct fz_page;
struct fz_device;
struct fz_pixmap;
struct fz_colorspace;
struct fz_separations;
struct fz_cookie;
struct fz_rect { float x0, y0, x1, y1; };
struct fz_matrix { float a, b, c, d, e, f; };

// Начало struct fz_stream из fitz/stream.h (MuPDF 1.28): поток со своими
// функциями чтения и перемотки. Обёртка умеет создать такой поток
// (fz_new_stream), а функция перемотки ставится прямой записью в поле — так
// делают и потоки самого MuPDF.
struct fz_stream
{
    int refs;
    int error;
    int eof;
    int progressive;
    long long pos;
    int avail;
    int bits;
    unsigned char* rp;
    unsigned char* wp;
    void* state;
    int (*next)(fz_context*, fz_stream*, size_t);
    void (*drop)(fz_context*, void*);
    void (*seek)(fz_context*, fz_stream*, long long, int);
};

typedef int (*PFN_StreamNext)(fz_context*, fz_stream*, size_t);
typedef void (*PFN_StreamDrop)(fz_context*, void*);
typedef fz_stream* (*PFN_NewStream)(void*, PFN_StreamNext, PFN_StreamDrop);
typedef void (*PFN_DropStream)(fz_stream*);
typedef fz_document* (*PFN_OpenDocumentWithStream)(const char*, fz_stream*);
typedef void (*PFN_DropDocument)(fz_document*);
typedef int (*PFN_CountPages)(fz_document*);
typedef int (*PFN_NeedsPassword)(fz_document*);
typedef fz_page* (*PFN_LoadPage)(fz_document*, int);
typedef void (*PFN_DropPage)(fz_page*);
typedef fz_rect (*PFN_BoundPage)(fz_page*);
typedef fz_colorspace* (*PFN_DeviceBgr)();
typedef fz_pixmap* (*PFN_NewPixmapWithData)(fz_colorspace*, int, int, fz_separations*, int, int, unsigned char*);
typedef void (*PFN_ClearPixmapWithValue)(fz_pixmap*, int);
typedef void (*PFN_DropPixmap)(fz_pixmap*);
typedef fz_device* (*PFN_NewDrawDevice)(fz_matrix, fz_pixmap*);
typedef void (*PFN_RunPage)(fz_page*, fz_device*, fz_matrix, fz_cookie*);
typedef void (*PFN_CloseDevice)(fz_device*);
typedef void (*PFN_DropDevice)(fz_device*);
typedef void (*PFN_SetMinLineWidth)(float);

struct MuPdf
{
    HMODULE module = nullptr;
    PFN_NewStream              NewStream = nullptr;
    PFN_DropStream             DropStream = nullptr;
    PFN_OpenDocumentWithStream OpenDocument = nullptr;
    PFN_DropDocument           DropDocument = nullptr;
    PFN_CountPages             CountPages = nullptr;
    PFN_NeedsPassword          NeedsPassword = nullptr;
    PFN_LoadPage               LoadPage = nullptr;
    PFN_DropPage               DropPage = nullptr;
    PFN_BoundPage              BoundPage = nullptr;
    PFN_DeviceBgr              DeviceBgr = nullptr;
    PFN_NewPixmapWithData      NewPixmap = nullptr;
    PFN_ClearPixmapWithValue   ClearPixmap = nullptr;
    PFN_DropPixmap             DropPixmap = nullptr;
    PFN_NewDrawDevice          NewDrawDevice = nullptr;
    PFN_RunPage                RunPage = nullptr;
    PFN_CloseDevice            CloseDevice = nullptr;
    PFN_DropDevice             DropDevice = nullptr;
    PFN_SetMinLineWidth        SetMinLineWidth = nullptr;
    bool ready = false;
};

static MuPdf g_pdf;

static CRITICAL_SECTION g_pdfLock;
static bool g_lockReady = false;

// MuPDF ищем ТОЛЬКО рядом с собой: полагаться на PATH в чужом процессе
// нельзя — там может оказаться посторонняя одноимённая библиотека. Флаг
// LOAD_WITH_ALTERED_SEARCH_PATH заставляет искать и её зависимости (среду
// выполнения Visual C++) сначала в той же папке, а не возле dllhost.exe.
template <typename T>
static bool Bind(T& fn, const char* name)
{
    fn = (T)(void*)GetProcAddress(g_pdf.module, name);
    return fn != nullptr;
}

static bool LoadMuPdf()
{
    if (g_pdf.ready) return true;

    wchar_t path[MAX_PATH];
    if (!GetModuleFileNameW(g_hInst, path, MAX_PATH)) return false;
    PathRemoveFileSpecW(path);
    if (!PathAppendW(path, L"mupdfcpp64.dll")) return false;

    g_pdf.module = LoadLibraryExW(path, nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!g_pdf.module) return false;

    // Декорированные имена MSVC функций mupdf::ll_fz_* (MuPDF 1.28).
    bool ok =
        Bind(g_pdf.NewStream, "?ll_fz_new_stream@mupdf@@YAPEAUfz_stream@@PEAXP6AHPEAUfz_context@@PEAU2@_K@ZP6AX10@Z@Z") &&
        Bind(g_pdf.DropStream, "?ll_fz_drop_stream@mupdf@@YAXPEAUfz_stream@@@Z") &&
        Bind(g_pdf.OpenDocument, "?ll_fz_open_document_with_stream@mupdf@@YAPEAUfz_document@@PEBDPEAUfz_stream@@@Z") &&
        Bind(g_pdf.DropDocument, "?ll_fz_drop_document@mupdf@@YAXPEAUfz_document@@@Z") &&
        Bind(g_pdf.CountPages, "?ll_fz_count_pages@mupdf@@YAHPEAUfz_document@@@Z") &&
        Bind(g_pdf.NeedsPassword, "?ll_fz_needs_password@mupdf@@YAHPEAUfz_document@@@Z") &&
        Bind(g_pdf.LoadPage, "?ll_fz_load_page@mupdf@@YAPEAUfz_page@@PEAUfz_document@@H@Z") &&
        Bind(g_pdf.DropPage, "?ll_fz_drop_page@mupdf@@YAXPEAUfz_page@@@Z") &&
        Bind(g_pdf.BoundPage, "?ll_fz_bound_page@mupdf@@YA?AUfz_rect@@PEAUfz_page@@@Z") &&
        Bind(g_pdf.DeviceBgr, "?ll_fz_device_bgr@mupdf@@YAPEAUfz_colorspace@@XZ") &&
        Bind(g_pdf.NewPixmap, "?ll_fz_new_pixmap_with_data@mupdf@@YAPEAUfz_pixmap@@PEAUfz_colorspace@@HHPEAUfz_separations@@HHPEAE@Z") &&
        Bind(g_pdf.ClearPixmap, "?ll_fz_clear_pixmap_with_value@mupdf@@YAXPEAUfz_pixmap@@H@Z") &&
        Bind(g_pdf.DropPixmap, "?ll_fz_drop_pixmap@mupdf@@YAXPEAUfz_pixmap@@@Z") &&
        Bind(g_pdf.NewDrawDevice, "?ll_fz_new_draw_device@mupdf@@YAPEAUfz_device@@Ufz_matrix@@PEAUfz_pixmap@@@Z") &&
        Bind(g_pdf.RunPage, "?ll_fz_run_page@mupdf@@YAXPEAUfz_page@@PEAUfz_device@@Ufz_matrix@@PEAUfz_cookie@@@Z") &&
        Bind(g_pdf.CloseDevice, "?ll_fz_close_device@mupdf@@YAXPEAUfz_device@@@Z") &&
        Bind(g_pdf.DropDevice, "?ll_fz_drop_device@mupdf@@YAXPEAUfz_device@@@Z") &&
        Bind(g_pdf.SetMinLineWidth, "?ll_fz_set_graphics_min_line_width@mupdf@@YAXM@Z");
    if (!ok)
    {
        FreeLibrary(g_pdf.module);
        g_pdf.module = nullptr;
        return false;
    }

    g_pdf.ready = true;
    return true;
}

// -------------------------------------------------------------- провайдер ---

class ThumbProvider : public IInitializeWithStream, public IThumbnailProvider
{
public:
    ThumbProvider() : _ref(1), _stream(nullptr) { InterlockedIncrement(&g_refModule); }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB qit[] =
        {
            QITABENT(ThumbProvider, IInitializeWithStream),
            QITABENT(ThumbProvider, IThumbnailProvider),
            { nullptr, 0 },
        };
        return QISearch(this, qit, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        ULONG r = InterlockedDecrement(&_ref);
        if (r == 0) delete this;
        return r;
    }

    // IInitializeWithStream
    IFACEMETHODIMP Initialize(IStream* stream, DWORD) override
    {
        if (_stream) return HRESULT_FROM_WIN32(ERROR_ALREADY_INITIALIZED);
        if (!stream) return E_INVALIDARG;
        return stream->QueryInterface(&_stream);
    }

    // IThumbnailProvider
    IFACEMETHODIMP GetThumbnail(UINT cx, HBITMAP* phbmp, WTS_ALPHATYPE* pdwAlpha) override;

private:
    ~ThumbProvider()
    {
        if (_stream) _stream->Release();
        InterlockedDecrement(&g_refModule);
    }

    LONG _ref;
    IStream* _stream;
};

// Поток MuPDF поверх IStream Проводника. Чтение по требованию: MuPDF сам
// решает, какие куски файла ему нужны для первой страницы (таблица ссылок в
// конце, объекты страницы), и в память попадают только они. Для документа на
// сотни мегабайт — и тем более в сетевой папке — это разница между «весь файл
// на каждый эскиз» и «несколько кусков». Вызывается из того же потока, что и
// GetThumbnail, — параллельного доступа к потоку тут нет.
struct StreamState
{
    IStream* stream;
    unsigned char buffer[64 * 1024];
};

static int StreamNext(fz_context*, fz_stream* stm, size_t)
{
    StreamState* state = (StreamState*)stm->state;
    ULONG got = 0;
    // Ошибка чтения — как конец файла: MuPDF откажет разбирать обрезанный
    // документ, и это закончится аккуратным отказом, а не исключением отсюда.
    if (FAILED(state->stream->Read(state->buffer, sizeof(state->buffer), &got)))
        got = 0;
    stm->rp = state->buffer;
    stm->wp = state->buffer + got;
    stm->pos += got;
    if (got == 0)
        return -1;   // EOF
    return *stm->rp++;
}

static void StreamSeek(fz_context*, fz_stream* stm, long long offset, int whence)
{
    StreamState* state = (StreamState*)stm->state;
    LARGE_INTEGER move;
    move.QuadPart = offset;
    ULARGE_INTEGER now = {};
    // SEEK_SET, SEEK_CUR, SEEK_END — те же 0, 1, 2, что у STREAM_SEEK_*.
    if (SUCCEEDED(state->stream->Seek(move, (DWORD)whence, &now)))
        stm->pos = (long long)now.QuadPart;
    stm->rp = state->buffer;
    stm->wp = state->buffer;
}

static void StreamDrop(fz_context*, void*)
{
    // Состояние живёт на стеке GetThumbnail, а IStream принадлежит провайдеру.
}

// Страница в DIB: белая бумага, содержимое, аннотации и поля — как в программе.
static HRESULT RenderFirstPage(IStream* stream, UINT cx, HBITMAP* phbmp)
{
    StreamState state = {};
    state.stream = stream;
    LARGE_INTEGER start = {};
    if (FAILED(stream->Seek(start, STREAM_SEEK_SET, nullptr))) return E_FAIL;

    fz_stream* stm = nullptr;
    fz_document* doc = nullptr;
    fz_page* page = nullptr;
    fz_pixmap* pix = nullptr;
    fz_device* dev = nullptr;
    HBITMAP hbmp = nullptr;
    HRESULT hr = E_FAIL;

    try
    {
        stm = g_pdf.NewStream(&state, StreamNext, StreamDrop);
        stm->seek = StreamSeek;
        doc = g_pdf.OpenDocument("application/pdf", stm);
        // Файл под паролем открытия (пустой пароль MuPDF уже пробовал сам):
        // без ключа страница была бы мусором — пусть будет обычный значок.
        if (doc && !g_pdf.NeedsPassword(doc) && g_pdf.CountPages(doc) > 0)
        {
            page = g_pdf.LoadPage(doc, 0);
            // Рамка страницы уже с её поворотом и обрезкой (CropBox).
            fz_rect box = g_pdf.BoundPage(page);
            float wPt = box.x1 - box.x0;
            float hPt = box.y1 - box.y0;
            if (wPt > 0.0f && hPt > 0.0f)
            {
                // Вписываем страницу в квадрат cx, сохраняя пропорции: лист А4
                // должен остаться листом, а не растянуться в квадрат.
                float scale = (wPt >= hPt) ? (float)cx / wPt : (float)cx / hPt;
                int w = (int)(wPt * scale + 0.5f);
                int h = (int)(hPt * scale + 0.5f);
                if (w < 1) w = 1;
                if (h < 1) h = 1;

                BITMAPINFO bmi = {};
                bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
                bmi.bmiHeader.biWidth = w;
                bmi.bmiHeader.biHeight = -h;   // сверху вниз, как у MuPDF
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = BI_RGB;

                void* bits = nullptr;
                hbmp = CreateDIBSection(nullptr, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
                if (hbmp && bits)
                {
                    const int stride = w * 4;
                    // BGRA прямо в память DIB; белая бумага под страницей.
                    pix = g_pdf.NewPixmap(g_pdf.DeviceBgr(), w, h, nullptr, 1, stride, (unsigned char*)bits);
                    g_pdf.ClearPixmap(pix, 255);
                    // На эскизе линии бланков тоньше пикселя иначе пропали бы.
                    g_pdf.SetMinLineWidth(1.0f);
                    fz_matrix identity = { 1, 0, 0, 1, 0, 0 };
                    fz_matrix ctm = { scale, 0, 0, scale, -box.x0 * scale, -box.y0 * scale };
                    dev = g_pdf.NewDrawDevice(identity, pix);
                    g_pdf.RunPage(page, dev, ctm, nullptr);
                    g_pdf.CloseDevice(dev);

                    // Непрозрачность: страница отдаётся как обычная картинка,
                    // иначе Проводник покажет её сквозь фон.
                    BYTE* px = (BYTE*)bits;
                    for (int i = 3; i < stride * h; i += 4) px[i] = 0xFF;

                    *phbmp = hbmp;
                    hbmp = nullptr;
                    hr = S_OK;
                }
            }
        }
    }
    catch (...)
    {
        // Битый или зашифрованный файл: MuPDF сообщает ошибку исключением.
        // Проводник покажет обычный значок.
        hr = E_FAIL;
    }

    // Освобождение не бросает исключений.
    if (dev) g_pdf.DropDevice(dev);
    if (pix) g_pdf.DropPixmap(pix);
    if (page) g_pdf.DropPage(page);
    if (doc) g_pdf.DropDocument(doc);
    if (stm) g_pdf.DropStream(stm);
    if (hbmp) DeleteObject(hbmp);
    return hr;
}

IFACEMETHODIMP ThumbProvider::GetThumbnail(UINT cx, HBITMAP* phbmp, WTS_ALPHATYPE* pdwAlpha)
{
    if (!phbmp || !pdwAlpha) return E_POINTER;
    *phbmp = nullptr;
    *pdwAlpha = WTSAT_UNKNOWN;
    if (!_stream || cx == 0) return E_FAIL;

    if (!g_lockReady) return E_FAIL;
    EnterCriticalSection(&g_pdfLock);
    bool ok = LoadMuPdf();
    // Контекст MuPDF у обёртки свой на каждый поток, но настройка толщины
    // линий и загрузка библиотеки — общие: держим один замок на всю работу.
    HRESULT hr = ok ? RenderFirstPage(_stream, cx, phbmp) : E_FAIL;
    LeaveCriticalSection(&g_pdfLock);

    if (SUCCEEDED(hr)) *pdwAlpha = WTSAT_RGB;
    return hr;
}

// ------------------------------------------------------------ фабрика COM ---

class ClassFactory : public IClassFactory
{
public:
    ClassFactory() : _ref(1) { InterlockedIncrement(&g_refModule); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        static const QITAB qit[] = { QITABENT(ClassFactory, IClassFactory), { nullptr, 0 } };
        return QISearch(this, qit, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    IFACEMETHODIMP_(ULONG) Release() override
    {
        ULONG r = InterlockedDecrement(&_ref);
        if (r == 0) delete this;
        return r;
    }

    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (outer) return CLASS_E_NOAGGREGATION;
        ThumbProvider* p = new (std::nothrow) ThumbProvider();
        if (!p) return E_OUTOFMEMORY;
        HRESULT hr = p->QueryInterface(riid, ppv);
        p->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override
    {
        if (lock) InterlockedIncrement(&g_refModule); else InterlockedDecrement(&g_refModule);
        return S_OK;
    }

private:
    ~ClassFactory() { InterlockedDecrement(&g_refModule); }
    LONG _ref;
};

// ---------------------------------------------------------------- экспорт ---

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!IsEqualCLSID(rclsid, CLSID_NexusPdfThumbProvider)) return CLASS_E_CLASSNOTAVAILABLE;
    ClassFactory* f = new (std::nothrow) ClassFactory();
    if (!f) return E_OUTOFMEMORY;
    HRESULT hr = f->QueryInterface(riid, ppv);
    f->Release();
    return hr;
}

STDAPI DllCanUnloadNow()
{
    return g_refModule == 0 ? S_OK : S_FALSE;
}

static HRESULT SetKeyValue(HKEY root, const wchar_t* sub, const wchar_t* name, const wchar_t* value)
{
    HKEY key = nullptr;
    LONG rc = RegCreateKeyExW(root, sub, 0, nullptr, 0, KEY_SET_VALUE, nullptr, &key, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);
    rc = RegSetValueExW(key, name, 0, REG_SZ, (const BYTE*)value,
                        (DWORD)((wcslen(value) + 1) * sizeof(wchar_t)));
    RegCloseKey(key);
    return HRESULT_FROM_WIN32(rc);
}

// Саморегистрация нужна для отладки и ручной установки; в поставке ключи пишет
// установщик, чтобы удаление программы гарантированно их убирало.
STDAPI DllRegisterServer()
{
    wchar_t path[MAX_PATH];
    if (!GetModuleFileNameW(g_hInst, path, MAX_PATH)) return E_FAIL;

    const wchar_t* clsid = L"CLSID\\{BA3A32DD-59A9-44FF-B7F2-FCF184469E12}";
    const wchar_t* appid = L"AppID\\{BA3A32DD-59A9-44FF-B7F2-FCF184469E12}";
    wchar_t inproc[MAX_PATH + 64];
    wsprintfW(inproc, L"%s\\InprocServer32", clsid);

    HRESULT hr = SetKeyValue(HKEY_CLASSES_ROOT, clsid, nullptr, kFriendlyName);
    if (SUCCEEDED(hr)) hr = SetKeyValue(HKEY_CLASSES_ROOT, inproc, nullptr, path);
    if (SUCCEEDED(hr)) hr = SetKeyValue(HKEY_CLASSES_ROOT, inproc, L"ThreadingModel", L"Apartment");
    // Пустой DllSurrogate = «размести меня в стандартном dllhost.exe». Пара
    // AppID у класса и ключ AppID с этим значением обязательны оба: без них
    // изолированная активация не находит класс.
    if (SUCCEEDED(hr)) hr = SetKeyValue(HKEY_CLASSES_ROOT, clsid, L"AppID",
                                        L"{BA3A32DD-59A9-44FF-B7F2-FCF184469E12}");
    if (SUCCEEDED(hr)) hr = SetKeyValue(HKEY_CLASSES_ROOT, appid, nullptr, kFriendlyName);
    if (SUCCEEDED(hr)) hr = SetKeyValue(HKEY_CLASSES_ROOT, appid, L"DllSurrogate", L"");
    if (SUCCEEDED(hr))
        hr = SetKeyValue(HKEY_CLASSES_ROOT,
                         L".pdf\\ShellEx\\{E357FCCD-A995-4576-B01F-234630154E96}",
                         nullptr, L"{BA3A32DD-59A9-44FF-B7F2-FCF184469E12}");
    if (SUCCEEDED(hr))
        hr = SetKeyValue(HKEY_CLASSES_ROOT,
                         L"NexusPdf.Document.1\\ShellEx\\{E357FCCD-A995-4576-B01F-234630154E96}",
                         nullptr, L"{BA3A32DD-59A9-44FF-B7F2-FCF184469E12}");

    if (SUCCEEDED(hr)) SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nullptr, nullptr);
    return hr;
}

STDAPI DllUnregisterServer()
{
    RegDeleteTreeW(HKEY_CLASSES_ROOT, L"CLSID\\{BA3A32DD-59A9-44FF-B7F2-FCF184469E12}");
    RegDeleteTreeW(HKEY_CLASSES_ROOT, L"AppID\\{BA3A32DD-59A9-44FF-B7F2-FCF184469E12}");
    RegDeleteKeyW(HKEY_CLASSES_ROOT, L".pdf\\ShellEx\\{E357FCCD-A995-4576-B01F-234630154E96}");
    RegDeleteKeyW(HKEY_CLASSES_ROOT, L"NexusPdf.Document.1\\ShellEx\\{E357FCCD-A995-4576-B01F-234630154E96}");
    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nullptr, nullptr);
    return S_OK;
}

BOOL WINAPI DllMain(HINSTANCE hInst, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hInst = hInst;
        DisableThreadLibraryCalls(hInst);
        InitializeCriticalSection(&g_pdfLock);
        g_lockReady = true;
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        // MuPDF намеренно НЕ выгружаем: Проводник может держать обработчик
        // живым, а повторная инициализация библиотеки в том же процессе
        // надёжностью не отличается.
        if (g_lockReady) { DeleteCriticalSection(&g_pdfLock); g_lockReady = false; }
    }
    return TRUE;
}
