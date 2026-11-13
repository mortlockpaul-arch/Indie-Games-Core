using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Content;

if (args.Length != 1 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: FNA.ShaderProbe <staged-Windows-effect.xnb>");
    return 2;
}
try
{
    using var game = new ProbeGame(Path.GetFullPath(args[0]));
    game.Run();
    return game.Passed ? 0 : 1;
}
catch (Exception e)
{
    Console.Error.WriteLine("FNA LOAD FAILED: " + e);
    return 1;
}

sealed class ProbeGame : Game
{
    readonly GraphicsDeviceManager graphics;
    readonly string asset;
    bool tested;
    XNAnimationRenderTest? renderer;
    public bool Passed { get; private set; }
    public ProbeGame(string asset)
    {
        this.asset = asset;
        graphics = new GraphicsDeviceManager(this);
        graphics.PreferredBackBufferWidth = 960;
        graphics.PreferredBackBufferHeight = 720;
        IsMouseVisible = true;
    }
    protected override void LoadContent()
    {
        base.LoadContent();
        XNAnimationRuntimeTest.Run(GraphicsDevice);
        var root = Path.GetDirectoryName(asset)!;
        var name = Path.GetFileNameWithoutExtension(asset);
        using var content = new ContentManager(Services, root);
        Console.WriteLine("Loading via FNA ContentManager: " + asset);
        using var effect = content.Load<Effect>(name);
        Console.WriteLine("LOAD OK");
        foreach (EffectParameter p in effect.Parameters)
            Console.WriteLine("PARAM: " + p.Name + " (" + p.ParameterType + ")");
        foreach (EffectTechnique t in effect.Techniques)
        {
            Console.WriteLine("TECHNIQUE: " + t.Name);
            foreach (EffectPass p in t.Passes) Console.WriteLine("  PASS: " + p.Name);
        }
        if (name.StartsWith("SkinnedModelBasicEffect", StringComparison.OrdinalIgnoreCase))
            ValidateXNAnimationEffect(effect);
        if (effect.Techniques.Count == 0) throw new InvalidDataException("Effect has no techniques");
        Passed = true;
        renderer = new XNAnimationRenderTest(GraphicsDevice);
        tested = true;
    }
    private static void ValidateXNAnimationEffect(Effect effect)
    {
        static EffectParameter Require(EffectParameterCollection collection, string name)
        {
            return collection[name] ?? throw new InvalidDataException("Missing parameter: " + name);
        }

        var bones = Require(effect.Parameters, "matBones");
        var material = Require(effect.Parameters, "material");
        var lights = Require(effect.Parameters, "lights");
        if (bones.Elements.Count != 80)
            throw new InvalidDataException($"Expected 80 bones, found {bones.Elements.Count}");
        if (lights.Elements.Count != 8)
            throw new InvalidDataException($"Expected 8 lights, found {lights.Elements.Count}");

        foreach (var member in new[] { "emissiveColor", "diffuseColor", "specularColor", "specularPower" })
            if (material.StructureMembers[member] == null)
                throw new InvalidDataException("Missing material." + member);

        for (int i = 0; i < 8; i++)
            foreach (var member in new[] { "position", "color" })
                if (lights.Elements[i].StructureMembers[member] == null)
                    throw new InvalidDataException($"Missing lights[{i}].{member}");

        string[] techniques = {
            "AnimatedModel_NoLight", "AnimatedModel_OneLight", "AnimatedModel_TwoLight",
            "AnimatedModel_FourLight", "AnimatedModel_SixLight", "AnimatedModel_EightLight",
            "AnimatedModel_OneLightWithNormal", "AnimatedModel_TwoLightWithNormal",
            "AnimatedModel_FourLightWithNormal", "AnimatedModel_SixLightWithNormal",
            "AnimatedModel_EightLightWithNormal"
        };
        foreach (var technique in techniques)
            if (effect.Techniques[technique] == null)
                throw new InvalidDataException("Missing technique: " + technique);

        Console.WriteLine("[SUCCESS] XNAnimation structure validation passed");
        Console.WriteLine("  Bones: 80; Lights: 8; Material members: 4; Techniques: 11");
        foreach (var technique in effect.Techniques)
        {
            var vertex = technique.Annotations["vertexShaderProfile"];
            var pixel = technique.Annotations["pixelShaderProfile"];
            Console.WriteLine($"  ANNOTATIONS {technique.Name}: vertex={(vertex == null ? "MISSING" : vertex.GetValueString())}, pixel={(pixel == null ? "MISSING" : pixel.GetValueString())}");
        }
    }
    protected override void Draw(GameTime gameTime)
    {
        GraphicsDevice.Clear(Color.CornflowerBlue);
        renderer?.Draw();
        base.Draw(gameTime);
    }
    protected override void UnloadContent()
    {
        renderer?.Dispose();
        base.UnloadContent();
    }
    protected override void Update(GameTime gameTime)
    {
        if (tested && renderer == null) Exit();
        if (Microsoft.Xna.Framework.Input.Keyboard.GetState().IsKeyDown(Microsoft.Xna.Framework.Input.Keys.Escape)) Exit();
        renderer?.Update((float)gameTime.TotalGameTime.TotalSeconds);
        base.Update(gameTime);
    }
}
