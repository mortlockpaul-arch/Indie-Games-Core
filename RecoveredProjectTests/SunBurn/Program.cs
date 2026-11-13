using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

const string sunBurnName = "SynapseGaming-SunBurn-Pro.dll";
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
            object? instance;
            EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> trace =
                (_, e) =>
                {
                    if (e.Exception is ArgumentOutOfRangeException range)
                    {
                        Console.Error.WriteLine($"[SUNBURN RANGE] Parameter: {range.ParamName ?? "(none)"}");
                        Console.Error.WriteLine(System.Environment.StackTrace);
                    }
                    else
                    {
                        Console.Error.WriteLine($"[SUNBURN FIRST CHANCE] {e.Exception.GetType().FullName}");
                    }
                };
            AppDomain.CurrentDomain.FirstChanceException += trace;
            try
            {
                instance = constructor.Invoke([Services, Content]);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= trace;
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
