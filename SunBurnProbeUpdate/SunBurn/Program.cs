using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

string sunBurnName = args.Length == 0 ? "SynapseGaming-SunBurn-Pro.dll" : args[0];
if (sunBurnName is not ("SynapseGaming-SunBurn-Pro.dll" or "SynapseGaming-SunBurn-Indie.dll"))
{
    Console.Error.WriteLine("Choose the SunBurn Pro or Indie assembly.");
    return 2;
}
string directory = AppContext.BaseDirectory;
Directory.SetCurrentDirectory(directory);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string candidate = Path.Combine(directory, name.Name + ".dll");
    return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
};

try
{
    using var game = new SunBurnProbe(Path.Combine(directory, sunBurnName));
    game.Run();
    return game.Result;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[FAIL] Game or graphics startup: {ex}");
    return 1;
}

sealed class SunBurnProbe : Game
{
    private readonly GraphicsDeviceManager graphics;
    private readonly string sunBurnPath;
    public int Result { get; private set; } = 1;

    public SunBurnProbe(string sunBurnPath)
    {
        this.sunBurnPath = sunBurnPath;
        graphics = new GraphicsDeviceManager(this)
        {
            PreferredBackBufferWidth = 640,
            PreferredBackBufferHeight = 360
        };
        Content.RootDirectory = "Content";
    }

    protected override void Initialize()
    {
        base.Initialize();
        Console.WriteLine($"[PASS] Graphics device created: {graphics.GraphicsDevice.GraphicsProfile}");
        Console.WriteLine($"FNA: {typeof(Game).Assembly.Location}");
        Console.WriteLine($"SunBurn: {sunBurnPath}");
        Console.WriteLine($"Content root: {Path.GetFullPath(Content.RootDirectory)}");

        try
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(sunBurnPath);
            var type = assembly.GetType("SynapseGaming.LightingSystem.Core.SunBurnCoreSystem", throwOnError: true)!;
            Console.WriteLine($"[PASS] Loaded {assembly.FullName}");
            var constructor = type.GetConstructor([typeof(IServiceProvider), typeof(Microsoft.Xna.Framework.Content.ContentManager)])
                ?? throw new MissingMethodException(type.FullName, ".ctor(IServiceProvider, ContentManager)");
            void ReportFileOrRangeError(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
            {
                string frames = e.Exception.StackTrace ?? string.Empty;
                if (!frames.Contains("SunBurnCoreSystem", StringComparison.Ordinal) &&
                    !Environment.StackTrace.Contains("SunBurnCoreSystem", StringComparison.Ordinal))
                    return;
                Console.Error.WriteLine($"[SUNBURN FIRST CHANCE] {e.Exception.GetType().Name}: {e.Exception.Message}");
            }

            object? instance;
            AppDomain.CurrentDomain.FirstChanceException += ReportFileOrRangeError;
            try
            {
                instance = constructor.Invoke([Services, Content]);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= ReportFileOrRangeError;
            }
            if (instance is IDisposable disposable) disposable.Dispose();
            Console.WriteLine("[PASS] SunBurnCoreSystem constructed");
            Result = 0;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            Console.Error.WriteLine($"[FAIL] SunBurnCoreSystem constructor: {ex.InnerException}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] SunBurn assembly or constructor resolution: {ex}");
        }
        finally
        {
            Exit();
        }
    }
}
