using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ShepherdTerm.Avalonia.Platform;

/// <summary>Which macOS notification path to use.</summary>
public enum MacNotifier
{
    /// <summary>UNUserNotificationCenter: attributed to Shepherd Term, clicking it opens the pane.</summary>
    Native,
    /// <summary><c>osascript display notification</c>: works without a bundle; clicks open Script Editor's owner.</summary>
    OsaScript,
    /// <summary>The user turned Shepherd Term's notifications off in System Settings: show nothing.</summary>
    None,
}

/// <summary>Where the one-time authorization request stands.</summary>
public enum MacNotificationAuthorization
{
    Pending,
    Granted,
    /// <summary>The user said no (or turned them off): respected, no fallback that would bypass it.</summary>
    Denied,
    /// <summary>The framework refused the app (unsigned/unbundled, error from the request): fall back.</summary>
    Failed,
}

/// <summary>The decision, pure so every OS tests it.</summary>
public static class MacNotificationPolicy
{
    /// <summary>
    /// UNUserNotificationCenter only works from an app bundle with a bundle id (it throws an
    /// Objective-C exception otherwise, which would end the process), so without one, or when the
    /// framework is missing or failed, osascript is used. A user's "no" is respected.
    /// </summary>
    public static MacNotifier Choose(string? bundleIdentifier, bool frameworkAvailable, MacNotificationAuthorization authorization, bool nativeFailed) =>
        string.IsNullOrWhiteSpace(bundleIdentifier) || !frameworkAvailable || nativeFailed ? MacNotifier.OsaScript
        : authorization switch
        {
            MacNotificationAuthorization.Failed => MacNotifier.OsaScript,
            MacNotificationAuthorization.Denied => MacNotifier.None,
            _ => MacNotifier.Native,
        };

    /// <summary>The authorization result from the completion handler's (granted, error) pair.</summary>
    public static MacNotificationAuthorization FromCompletion(bool granted, bool hasError) =>
        granted ? MacNotificationAuthorization.Granted
        : hasError ? MacNotificationAuthorization.Failed
        : MacNotificationAuthorization.Denied;
}

/// <summary>
/// Native macOS notifications through UNUserNotificationCenter, called through the Objective-C
/// runtime (no binding library). Authorization is requested once (<see cref="Prepare"/>); a
/// delegate class created at run time shows notifications while the app is frontmost and reports
/// clicks with the request identifier (our notification id). The completion handlers are blocks:
/// the one we pass is a global block literal (static memory, no captures); the ones we receive are
/// called through their invoke pointer. Every call checks first (bundle id, framework, classes),
/// because an Objective-C exception can't be caught here. Never throws; any failure switches to
/// the osascript path.
/// </summary>
internal static class MacUserNotifications
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string Framework = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";
    private const string DelegateClassName = "STermUserNotificationDelegate";

    private static int _prepared;
    private static int _authorization = (int)MacNotificationAuthorization.Pending;
    private static bool _nativeFailed;
    private static bool? _available;
    private static string? _bundleId;
    private static nint _center;
    private static nint _delegate;

    // Kept alive for the process: native code holds their function pointers.
    private static AuthCompletion? _authCompletion;
    private static DidReceiveResponse? _didReceive;
    private static WillPresentNotification? _willPresent;
    private static nint _authBlock;

    /// <summary>A notification was clicked: its identifier (any thread).</summary>
    public static event Action<string>? Activated;

    public static MacNotificationAuthorization Authorization => (MacNotificationAuthorization)Volatile.Read(ref _authorization);

    /// <summary>The path <see cref="OsNotifications"/> should take now.</summary>
    public static MacNotifier Current
    {
        get
        {
            if (!OperatingSystem.IsMacOS())
                return MacNotifier.OsaScript;
            Prepare();
            return MacNotificationPolicy.Choose(_bundleId, _available == true, Authorization, _nativeFailed);
        }
    }

    /// <summary>Once: checks the bundle and framework, sets the delegate and asks for permission.</summary>
    public static void Prepare()
    {
        if (!OperatingSystem.IsMacOS() || Interlocked.Exchange(ref _prepared, 1) == 1)
            return;
        try
        {
            _bundleId = MainBundleIdentifier();
            _available = !string.IsNullOrWhiteSpace(_bundleId)
                && NativeLibrary.TryLoad(Framework, out _)
                && objc_getClass("UNUserNotificationCenter") != 0
                && objc_getClass("UNMutableNotificationContent") != 0;
            if (_available != true)
                return;
            var pool = objc_autoreleasePoolPush();
            try
            {
                _center = Send(objc_getClass("UNUserNotificationCenter"), Sel("currentNotificationCenter"));
                if (_center == 0)
                {
                    _available = false;
                    return;
                }
                _delegate = CreateDelegate();
                if (_delegate != 0)
                    Send(_center, Sel("setDelegate:"), _delegate);
                _authBlock = GlobalBlock(Marshal.GetFunctionPointerForDelegate(_authCompletion = OnAuthorization),
                    RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "v@?B@" : "v@?c@");
                // Alert | Sound (UNAuthorizationOptionAlert = 1 << 2, Sound = 1 << 1).
                SendOptionsBlock(_center, Sel("requestAuthorizationWithOptions:completionHandler:"), (nuint)(4 | 2), _authBlock);
            }
            finally
            {
                objc_autoreleasePoolPop(pool);
            }
        }
        catch (Exception ex)
        {
            _nativeFailed = true;
            Debug.WriteLine($"[MacUserNotifications] prepare failed: {ex.GetType().Name}");
        }
    }

    /// <summary>Posts a notification; false when it couldn't (the caller falls back to osascript).</summary>
    public static bool TryShow(string title, string body, string subtitle, string identifier)
    {
        if (Current != MacNotifier.Native || _center == 0)
            return false;
        try
        {
            var pool = objc_autoreleasePoolPush();
            try
            {
                var content = Send(Send(objc_getClass("UNMutableNotificationContent"), Sel("alloc")), Sel("init"));
                if (content == 0)
                    return false;
                Send(content, Sel("setTitle:"), NSString(title));
                if (body.Length > 0)
                    Send(content, Sel("setBody:"), NSString(body));
                if (subtitle.Length > 0)
                    Send(content, Sel("setSubtitle:"), NSString(subtitle));
                var request = Send(objc_getClass("UNNotificationRequest"), Sel("requestWithIdentifier:content:trigger:"),
                    NSString(identifier.Length > 0 ? identifier : Guid.NewGuid().ToString("N")), content, 0);
                Send(content, Sel("release"));
                if (request == 0)
                    return false;
                Send(_center, Sel("addNotificationRequest:withCompletionHandler:"), request, 0);
                return true;
            }
            finally
            {
                objc_autoreleasePoolPop(pool);
            }
        }
        catch (Exception ex)
        {
            _nativeFailed = true;
            Debug.WriteLine($"[MacUserNotifications] show failed: {ex.GetType().Name}");
            return false;
        }
    }

    private static string? MainBundleIdentifier()
    {
        var pool = objc_autoreleasePoolPush();
        try
        {
            var bundle = Send(objc_getClass("NSBundle"), Sel("mainBundle"));
            var id = bundle == 0 ? 0 : Send(bundle, Sel("bundleIdentifier"));
            return id == 0 ? null : Marshal.PtrToStringUTF8(Send(id, Sel("UTF8String")));
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    // ── Callbacks (any thread) ───────────────────────────────────

    private static void OnAuthorization(nint block, byte granted, nint error) =>
        Volatile.Write(ref _authorization, (int)MacNotificationPolicy.FromCompletion(granted != 0, error != 0));

    // userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:
    private static void OnDidReceive(nint self, nint cmd, nint center, nint response, nint completion)
    {
        try
        {
            var notification = Send(response, Sel("notification"));
            var request = notification == 0 ? 0 : Send(notification, Sel("request"));
            var id = request == 0 ? 0 : Send(request, Sel("identifier"));
            var text = id == 0 ? null : Marshal.PtrToStringUTF8(Send(id, Sel("UTF8String")));
            if (!string.IsNullOrEmpty(text))
                Activated?.Invoke(text);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MacUserNotifications] click failed: {ex.GetType().Name}");
        }
        finally
        {
            if (completion != 0)
                Marshal.GetDelegateForFunctionPointer<BlockVoid>(Marshal.ReadIntPtr(completion, 16))(completion);
        }
    }

    // userNotificationCenter:willPresentNotification:withCompletionHandler: — show it while the app is frontmost
    // (the app only posts when its main window isn't active, e.g. a tool window has focus).
    private static void OnWillPresent(nint self, nint cmd, nint center, nint notification, nint completion)
    {
        if (completion != 0)
            Marshal.GetDelegateForFunctionPointer<BlockOptions>(Marshal.ReadIntPtr(completion, 16))(completion, (nuint)(16 | 8 | 2)); // Banner | List | Sound
    }

    private static nint CreateDelegate()
    {
        var cls = objc_getClass(DelegateClassName);
        if (cls == 0)
        {
            cls = objc_allocateClassPair(objc_getClass("NSObject"), DelegateClassName, 0);
            if (cls == 0)
                return 0;
            if (objc_getProtocol("UNUserNotificationCenterDelegate") is var protocol and not 0)
                class_addProtocol(cls, protocol);
            class_addMethod(cls, Sel("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:"),
                Marshal.GetFunctionPointerForDelegate(_didReceive = OnDidReceive), "v@:@@@?");
            class_addMethod(cls, Sel("userNotificationCenter:willPresentNotification:withCompletionHandler:"),
                Marshal.GetFunctionPointerForDelegate(_willPresent = OnWillPresent), "v@:@@@?");
            objc_registerClassPair(cls);
        }
        // Retained for the process (the center keeps its delegate weakly).
        return Send(Send(cls, Sel("alloc")), Sel("init"));
    }

    /// <summary>
    /// A global block literal (Clang's layout: isa, flags, reserved, invoke, descriptor) in memory
    /// that is never freed: Block_copy of a global block returns it unchanged.
    /// </summary>
    private static nint GlobalBlock(nint invoke, string signature)
    {
        const int BlockIsGlobal = 1 << 28, BlockHasSignature = 1 << 30;
        var isa = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock");
        var sig = Marshal.StringToCoTaskMemUTF8(signature);
        var descriptor = Marshal.AllocHGlobal(3 * IntPtr.Size);
        Marshal.WriteIntPtr(descriptor, 0, 0);                          // reserved
        Marshal.WriteIntPtr(descriptor, IntPtr.Size, 32);               // size of the literal
        Marshal.WriteIntPtr(descriptor, 2 * IntPtr.Size, sig);          // signature (no copy/dispose helpers)
        var block = Marshal.AllocHGlobal(32);
        Marshal.WriteIntPtr(block, 0, isa);
        Marshal.WriteInt32(block, 8, BlockIsGlobal | BlockHasSignature);
        Marshal.WriteInt32(block, 12, 0);
        Marshal.WriteIntPtr(block, 16, invoke);
        Marshal.WriteIntPtr(block, 24, descriptor);
        return block;
    }

    private static nint NSString(string text)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return Send(objc_getClass("NSString"), Sel("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    private static nint Sel(string name) => sel_registerName(name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void AuthCompletion(nint block, byte granted, nint error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DidReceiveResponse(nint self, nint cmd, nint center, nint response, nint completion);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void WillPresentNotification(nint self, nint cmd, nint center, nint notification, nint completion);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BlockVoid(nint block);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void BlockOptions(nint block, nuint options);

    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint objc_getProtocol(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC)] private static extern nint objc_allocateClassPair(nint superclass, string name, nint extraBytes);
    [DllImport(ObjC)] private static extern void objc_registerClassPair(nint cls);
    [DllImport(ObjC)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool class_addMethod(nint cls, nint name, nint imp, string types);
    [DllImport(ObjC)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool class_addProtocol(nint cls, nint protocol);
    [DllImport(ObjC)] private static extern nint objc_autoreleasePoolPush();
    [DllImport(ObjC)] private static extern void objc_autoreleasePoolPop(nint pool);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint a);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint a, nint b);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint Send(nint receiver, nint selector, nint a, nint b, nint c);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern void SendOptionsBlock(nint receiver, nint selector, nuint options, nint block);
}
