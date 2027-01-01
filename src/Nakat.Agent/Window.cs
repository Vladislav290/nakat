using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nakat.Agent;

/// <summary>Что показать на экране WinPE.</summary>
internal sealed class Screen
{
    public string Title = "", Detail = "", Error = "", Note = "";
    public bool Failed;
    public string[] Steps = [];
    public int Step;
    public double Fraction;
    public string Right = "";
    public bool Finished;
}

/// <summary>Полноэкранное окно на чистом Win32: в WinPE нет ни .NET, ни DirectX, ни темы оформления.</summary>
internal static unsafe partial class Window
{
    [StructLayout(LayoutKind.Sequential)]
    struct WndClass { public uint Style; public delegate* unmanaged<nint, uint, nint, nint, nint> Proc; public int ClassExtra, WindowExtra; public nint Instance, Icon, Cursor, Background; public char* Menu, Name; }
    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct PaintStruct { public nint Dc; public int Erase; public Rect Paint; public int Restore, Update; public fixed byte Reserved[32]; }
    [StructLayout(LayoutKind.Sequential)]
    struct Message { public nint Window; public uint Id; public nint W, L; public uint Time; public int X, Y; public uint Private; }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassW")] private static partial ushort RegisterClass(WndClass* c);
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")] private static partial nint DefWindowProc(nint w, uint m, nint wp, nint lp);
    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")] private static partial int GetMessage(Message* m, nint w, uint min, uint max);
    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")] private static partial nint DispatchMessage(Message* m);
    [LibraryImport("user32.dll")] private static partial int TranslateMessage(Message* m);
    [LibraryImport("user32.dll")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32.dll")] private static partial nint SetTimer(nint w, nint id, uint ms, nint proc);
    [LibraryImport("user32.dll")] private static partial int InvalidateRect(nint w, nint rect, int erase);
    [LibraryImport("user32.dll")] private static partial nint BeginPaint(nint w, PaintStruct* p);
    [LibraryImport("user32.dll")] private static partial int EndPaint(nint w, PaintStruct* p);
    [LibraryImport("user32.dll")] private static partial int GetClientRect(nint w, Rect* r);
    [LibraryImport("user32.dll")] private static partial int FillRect(nint dc, Rect* r, nint brush);
    [LibraryImport("user32.dll", EntryPoint = "DrawTextW")] private static partial int DrawText(nint dc, char* text, int length, Rect* r, uint format);
    [LibraryImport("user32.dll")] private static partial void PostQuitMessage(int code);
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")] private static partial int PostMessage(nint w, uint m, nint wp, nint lp);
    [LibraryImport("user32.dll")] private static partial int ShowCursor(int show);
    [LibraryImport("gdi32.dll", EntryPoint = "AddFontResourceExW", StringMarshalling = StringMarshalling.Utf16)] private static partial int AddFontResourceEx(string file, uint flags, nint reserved);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial nint CreateCompatibleBitmap(nint dc, int w, int h);
    [LibraryImport("gdi32.dll")] private static partial nint SelectObject(nint dc, nint o);
    [LibraryImport("gdi32.dll")] private static partial int DeleteObject(nint o);
    [LibraryImport("gdi32.dll")] private static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32.dll")] private static partial int BitBlt(nint dc, int x, int y, int w, int h, nint src, int sx, int sy, uint op);
    [LibraryImport("gdi32.dll")] private static partial nint CreateSolidBrush(uint color);
    [LibraryImport("gdi32.dll")] private static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("gdi32.dll")] private static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32.dll", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateFont(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike, uint charset, uint outp, uint clip, uint quality, uint pitch, string face);

    const uint Background = 0x1A1210, Track = 0x3A2E2A, Accent = 0xF5A04A, White = 0xF7F3F0, Dim = 0xA89B93, Green = 0x8FC96B, Red = 0x6B6BF0;

    static nint _window;
    static Screen _screen = new();
    static Action<int>? _onKey;

    public static void Show(Screen screen) => Volatile.Write(ref _screen, screen);
    public static void Close() => PostMessage(_window, 0x0010, 0, 0);

    public static void Run(Action<int> onKey)
    {
        _onKey = onKey;
        foreach (string font in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.ttf")) AddFontResourceEx(font, 0x10, 0);
        fixed (char* name = "NakatAgent")
        {
            var c = new WndClass { Style = 3, Proc = &Proc, Name = name };
            RegisterClass(&c);
        }
        _window = CreateWindowEx(8, "NakatAgent", T("Накат"), 0x90000000, 0, 0, GetSystemMetrics(0), GetSystemMetrics(1), 0, 0, 0, 0);
        ShowCursor(0);
        SetTimer(_window, 1, 200, 0);
        Message m;
        while (GetMessage(&m, 0, 0, 0) > 0)
        {
            TranslateMessage(&m);
            DispatchMessage(&m);
        }
    }

    [UnmanagedCallersOnly]
    static nint Proc(nint w, uint m, nint wp, nint lp)
    {
        switch (m)
        {
            case 0x000F: Paint(w); return 0;
            case 0x0014: return 1;
            case 0x0113: InvalidateRect(w, 0, 0); return 0;
            case 0x0100: _onKey?.Invoke((int)wp); return 0;
            case 0x0002: PostQuitMessage(0); return 0;
        }
        return DefWindowProc(w, m, wp, lp);
    }

    static void Paint(nint w)
    {
        PaintStruct ps;
        nint target = BeginPaint(w, &ps);
        Rect r;
        GetClientRect(w, &r);
        nint dc = CreateCompatibleDC(target), bitmap = CreateCompatibleBitmap(target, r.Right, r.Bottom), oldBitmap = SelectObject(dc, bitmap);
        Draw(dc, r.Right, r.Bottom, Volatile.Read(ref _screen));
        BitBlt(target, 0, 0, r.Right, r.Bottom, dc, 0, 0, 0x00CC0020);
        SelectObject(dc, oldBitmap);
        DeleteObject(bitmap);
        DeleteDC(dc);
        EndPaint(w, &ps);
    }

    static void Draw(nint dc, int width, int height, Screen s)
    {
        Fill(dc, 0, 0, width, height, Background);
        SetBkMode(dc, 1);
        // Все размеры от высоты экрана: одинаково на 1024×768 и на 4K.
        int unit = Math.Max(8, height / 90), column = Math.Min(width * 8 / 10, unit * 90), x = (width - column) / 2, y = height / 9;

        Text(dc, T("Накат"), x, y, column, unit * 3, 600, s.Failed ? Red : Accent);
        y += unit * 5;
        y += Text(dc, s.Title, x, y, column, unit * 4, 600, White, wrap: true) + unit * 2;

        if (s.Error.Length > 0)
        {
            y += Text(dc, s.Error, x, y, column, unit * 9 / 4, 400, White, wrap: true) + unit * 3;
            Text(dc, s.Note, x, y, column, unit * 2, 400, Dim, wrap: true);
            return;
        }

        for (int i = 0; i < s.Steps.Length; i++)
        {
            bool done = i < s.Step || s.Finished, now = i == s.Step && !s.Finished;
            Fill(dc, x, y + unit * 9 / 8, x + unit, y + unit * 9 / 8 + unit, done ? Green : now ? Accent : Track);
            Text(dc, s.Steps[i], x + unit * 3, y, column, unit * 5 / 2, now ? 600 : 400, now ? White : Dim);
            y += unit * 4;
        }

        y += unit * 2;
        Text(dc, $"{Math.Floor(s.Fraction * 100):0} %", x, y, column, unit * 6, 600, White);
        Text(dc, s.Right, x, y + unit * 3, column, unit * 9 / 4, 400, Dim, right: true);
        y += unit * 8;
        Fill(dc, x, y, x + column, y + unit, Track);
        Fill(dc, x, y, x + (int)(column * s.Fraction), y + unit, s.Finished ? Green : Accent);
        y += unit * 2;
        Text(dc, s.Detail, x, y, column, unit * 9 / 4, 400, Dim);
        Text(dc, s.Note, x, height - unit * 8, column, unit * 2, 400, Dim, wrap: true);
    }

    static void Fill(nint dc, int l, int t, int r, int b, uint color)
    {
        nint brush = CreateSolidBrush(color);
        var rect = new Rect { Left = l, Top = t, Right = r, Bottom = b };
        FillRect(dc, &rect, brush);
        DeleteObject(brush);
    }

    static int Text(nint dc, string text, int x, int y, int width, int size, int weight, uint color, bool wrap = false, bool right = false)
    {
        if (text.Length == 0) return 0;
        nint font = CreateFont(-size, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI"), old = SelectObject(dc, font);
        SetTextColor(dc, color);
        var r = new Rect { Left = x, Top = y, Right = x + width, Bottom = y + size * 12 };
        // Без префиксов &, с переносом по словам, по правому краю при необходимости.
        int height;
        fixed (char* p = text) height = DrawText(dc, p, text.Length, &r, 0x800u | (wrap ? 0x10u : 0x20u) | (right ? 2u : 0u));
        SelectObject(dc, old);
        DeleteObject(font);
        return height;
    }
}
