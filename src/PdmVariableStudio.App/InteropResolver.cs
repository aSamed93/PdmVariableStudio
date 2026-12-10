using System;
using System.IO;
using System.Reflection;
using PdmVariableStudio.Core.Abstractions;

namespace PdmVariableStudio.App;

/// <summary>
/// <c>EPDM.Interop.epdm</c>'yi sürümüne bakmadan exe klasöründen yükler.
/// </summary>
/// <remarks>
/// <para>
/// Interop güçlü adlı bir derleme ve derleme sürümü PDM ana sürümüyle birlikte değişiyor
/// (ör. PDM 2026 istemcisinde 5.29.0.0). Uygulama derlendiği makinedeki sürüme TAM sürümle
/// bağlanıyor; kurulum ise interop'u bilinçli olarak hedef makinedeki PDM istemcisinden
/// kopyalıyor (yeniden dağıtım hakkımız yok). İki sürüm farklıysa CLR yüklemeyi
/// <c>FileLoadException</c> ile reddeder ve uygulama ilk PDM çağrısında düşerdi — yani
/// geliştirme makinesindekinden farklı PDM sürümü kullanan HER müşteride.
/// </para>
/// <para>
/// Bu işleyici yalnızca bağlama BAŞARISIZ olduğunda devreye girer; sürümler eşleşiyorsa hiç
/// çağrılmaz ve davranış değişmez. Kullanılan API yüzeyi (IEdmVault5 … IEdmEnumeratorVariable)
/// PDM sürümleri arasında COM arayüzü olarak sabittir; değişen yalnızca derleme numarası.
/// </para>
/// <para>
/// <see cref="Install"/>, herhangi bir EPDM tipine dokunulmadan ÖNCE çağrılmalıdır; bu sınıf
/// da bu yüzden interop'a referans vermez.
/// </para>
/// </remarks>
internal static class InteropResolver
{
    private const string InteropName = "EPDM.Interop.epdm";

    private static readonly object Gate = new();
    private static Assembly? _resolved;
    private static IStudioLog? _log;

    [ThreadStatic]
    private static bool _resolving;

    public static void Install(IStudioLog log)
    {
        _log = log;
        AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
    }

    private static Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args)
    {
        AssemblyName requested;
        try
        {
            requested = new AssemblyName(args.Name);
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (!string.Equals(requested.Name, InteropName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Yükleme sırasında aynı ad için olay yeniden tetiklenirse (bağlama ilkesi) sonsuz
        // özyineleme olmasın: ikinci girişte vazgeçilir, ilk giriş sonucu belirler.
        if (_resolving)
        {
            return null;
        }

        lock (Gate)
        {
            if (_resolved is not null)
            {
                return _resolved;
            }

            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, InteropName + ".dll");
            if (!File.Exists(path))
            {
                _log?.Error($"{InteropName} bulunamadı: {path}. PDM istemcisi kurulu mu, kurulum " +
                            "interop'u kopyalayabildi mi?");
                return null;
            }

            _resolving = true;
            try
            {
                var found = AssemblyName.GetAssemblyName(path);
                // LoadFile: bağlama ilkesi (policy) ve olağan yoklama UYGULANMAZ. LoadFrom
                // aynı dosyayı yeniden istenen kimlikle eşleştirmeye çalışıp yine reddederdi.
                _resolved = Assembly.LoadFile(path);
                _log?.Info($"{InteropName} sürüm farkıyla yüklendi: istenen {requested.Version}, " +
                           $"bulunan {found.Version} ({path}).");
                return _resolved;
            }
            catch (Exception exception) when (exception is IOException or BadImageFormatException
                                                  or UnauthorizedAccessException)
            {
                _log?.Error($"{InteropName} yüklenemedi: {path}.", exception);
                return null;
            }
            finally
            {
                _resolving = false;
            }
        }
    }
}
