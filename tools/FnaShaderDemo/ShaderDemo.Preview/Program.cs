using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

if (args.Length < 1 || args.Length > 2 || !File.Exists(args[0]) || (args.Length == 2 && args[1] != "--allow-unknown"))
{
    Console.Error.WriteLine("Usage: ShaderDemo.Preview.exe <effect.fxb> [--allow-unknown]");
    return 2;
}
try { using var game = new ShaderPreview(args[0], args.Length == 2); game.Run(); return 0; }
catch (Exception ex) { Console.Error.WriteLine("FNA preview failed: " + ex); return 1; }

internal sealed class ShaderPreview : Game
{
    private readonly GraphicsDeviceManager graphics;
    private readonly string file;
    private Effect effect = null!;
    private BasicEffect basic = null!;
    private VertexPositionNormalTexture[] vertices = Array.Empty<VertexPositionNormalTexture>();
    private short[] indices = Array.Empty<short>();
    private bool useRecoveredEffect;
    private bool rotate = true;
    private bool previousE, previousSpace, previousT;
    private float angle, yaw = 0.5f, pitch = 0.3f, distance = 5.5f;
    private MouseState previousMouse;
    private int techniqueIndex;
    private bool warned;
    private readonly bool allowUnknown;
    private bool shaderAllowed;
    private string safetyReason = "Not classified";
    private int modelIndex;
    private float ambient = 0.25f, coneAngle = 0.7f, coneDecay = 1f, lightStrength = 2f;
    private Vector3 lightPosition = new(2.5f, 4f, 3f);
    private KeyboardState previousKeys;
    private static readonly string[] ModelNames = { "Cube", "Sphere", "Plane", "Torus" };

    public ShaderPreview(string path, bool allowUnknownEffects)
    {
        file = path;
        allowUnknown = allowUnknownEffects;
        graphics = new GraphicsDeviceManager(this)
        {
            PreferredBackBufferWidth = 1000,
            PreferredBackBufferHeight = 700,
            PreferMultiSampling = false
        };
        IsMouseVisible = true;
        Window.Title = "FNA 3D Shader Preview | E shader | T technique | SPACE rotate | ESC exit";
    }

    protected override void LoadContent()
    {
        basic = new BasicEffect(GraphicsDevice)
        {
            VertexColorEnabled = false,
            TextureEnabled = false,
            LightingEnabled = true,
            PreferPerPixelLighting = true,
            DiffuseColor = new Vector3(0.7f, 0.82f, 1f),
            AmbientLightColor = new Vector3(0.22f)
        };
        basic.EnableDefaultLighting();
        CreateCube();
        UpdateTitle();
        byte[] bytes = File.ReadAllBytes(file);
        Console.WriteLine($"Loading {file} ({bytes.Length} bytes)");
        effect = new Effect(GraphicsDevice, bytes);
        Console.WriteLine($"Loaded. Techniques: {effect.Techniques.Count}, parameters: {effect.Parameters.Count}");
        foreach (EffectTechnique t in effect.Techniques)
            Console.WriteLine($"Technique: {t.Name}, passes: {t.Passes.Count}");
        foreach (EffectParameter p in effect.Parameters)
            Console.WriteLine($"Parameter: {p.Name} ({p.ParameterType}, {p.ParameterClass})");
        ClassifyShader();
        Console.WriteLine("3D preview ready. 1-4: models; E: shader; T: technique; Space: rotate; drag: orbit; wheel: zoom.");
        Console.WriteLine("Light: arrow keys move X/Z; PageUp/PageDown move Y; [ ] cone; -/+ strength; ,/. ambient; ;/' decay; R reset.");
        previousMouse = Mouse.GetState();
    }

    // Heuristic classification only: this is not a shader sandbox or a GPU safety guarantee.
    // Never run a shader that has already caused a driver timeout in this workflow.
    private void ClassifyShader()
    {
        string filename = Path.GetFileName(file);
        if (filename.Equals("RoundLine.fxb", StringComparison.OrdinalIgnoreCase))
        {
            shaderAllowed = false;
            safetyReason = "BLOCKED: RoundLine.fxb previously caused an AMD driver timeout";
        }
        else
        {
            bool hasWorld = HasMatrix("xWorld") || HasMatrix("world") || HasMatrix("World");
            bool hasView = HasMatrix("xView") || HasMatrix("view") || HasMatrix("View");
            bool hasProjection = HasMatrix("xProjection") || HasMatrix("projection") || HasMatrix("Projection");
            bool hasWvp = HasMatrix("WorldViewProjection") || HasMatrix("xWorldViewProjection");
            bool likely3D = (hasWorld && hasView && hasProjection) || hasWvp;
            shaderAllowed = likely3D || allowUnknown;
            safetyReason = likely3D
                ? "LIKELY 3D: recognised transform matrices (not a safety guarantee)"
                : allowUnknown
                    ? "UNKNOWN: manually enabled using --allow-unknown (GPU risk)"
                    : "UNKNOWN: missing recognised 3D transform matrices; rendering disabled";
        }
        Console.WriteLine($"Shader classification: {safetyReason}");
        Console.WriteLine($"Effect file: {Path.GetFullPath(file)}; technique count: {effect.Techniques.Count}");
        if (!shaderAllowed)
            Console.Error.WriteLine("Pressing E will NOT execute this shader. BasicEffect remains active.");
    }

    private bool HasMatrix(string name)
    {
        var parameter = effect.Parameters[name];
        return parameter != null && parameter.ParameterType == EffectParameterType.Single &&
               parameter.ParameterClass == EffectParameterClass.Matrix;
    }

    private void CreateCube()
    {
        var v = new System.Collections.Generic.List<VertexPositionNormalTexture>();
        var ix = new System.Collections.Generic.List<short>();
        void Face(Vector3 normal, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            short start = checked((short)v.Count);
            v.Add(new VertexPositionNormalTexture(a, normal, new Vector2(0, 0)));
            v.Add(new VertexPositionNormalTexture(b, normal, new Vector2(1, 0)));
            v.Add(new VertexPositionNormalTexture(c, normal, new Vector2(1, 1)));
            v.Add(new VertexPositionNormalTexture(d, normal, new Vector2(0, 1)));
            ix.AddRange(new short[] { start, (short)(start + 1), (short)(start + 2), start, (short)(start + 2), (short)(start + 3) });
        }
        float s = 1f;
        Face(Vector3.Forward,  new(-s,-s,-s), new(-s,s,-s), new(s,s,-s), new(s,-s,-s));
        Face(Vector3.Backward, new(s,-s,s), new(s,s,s), new(-s,s,s), new(-s,-s,s));
        Face(Vector3.Left,     new(-s,-s,s), new(-s,s,s), new(-s,s,-s), new(-s,-s,-s));
        Face(Vector3.Right,    new(s,-s,-s), new(s,s,-s), new(s,s,s), new(s,-s,s));
        Face(Vector3.Up,       new(-s,s,-s), new(-s,s,s), new(s,s,s), new(s,s,-s));
        Face(Vector3.Down,     new(-s,-s,s), new(-s,-s,-s), new(s,-s,-s), new(s,-s,s));
        vertices = v.ToArray();
        indices = ix.ToArray();
    }

    private void UpdateTitle()
    {
        Window.Title = $"FNA 3D | {ModelNames[modelIndex]} | {(useRecoveredEffect ? "Recovered" : "BasicEffect")} | E shader | T technique | 1-4 model";
    }

    private void SetModel(int index)
    {
        if (index == modelIndex && vertices.Length > 0) return;
        modelIndex = index;
        switch (index)
        {
            case 0: CreateCube(); break;
            case 1: CreateSphere(); break;
            case 2: CreatePlane(); break;
            case 3: CreateTorus(); break;
        }
        Console.WriteLine($"Model: {ModelNames[index]}, vertices: {vertices.Length}, triangles: {indices.Length / 3}");
        UpdateTitle();
    }

    // Parametric mesh with consistent triangle topology; Culling is disabled for recovered shaders.
    private void CreateParametric(int segments, int rings, Func<float, float, Vector3> position,
                                  Func<float, float, Vector3> normal)
    {
        var v = new VertexPositionNormalTexture[(segments + 1) * (rings + 1)];
        var ix = new short[segments * rings * 6];
        for (int j = 0; j <= rings; j++)
        for (int i = 0; i <= segments; i++)
        {
            float u = i / (float)segments, w = j / (float)rings;
            v[j * (segments + 1) + i] = new VertexPositionNormalTexture(
                position(u, w), Vector3.Normalize(normal(u, w)), new Vector2(u, w));
        }
        int k = 0;
        for (int j = 0; j < rings; j++)
        for (int i = 0; i < segments; i++)
        {
            short a = checked((short)(j * (segments + 1) + i));
            short b = checked((short)(a + 1));
            short c = checked((short)(a + segments + 1));
            short d = checked((short)(c + 1));
            ix[k++] = a; ix[k++] = c; ix[k++] = b;
            ix[k++] = b; ix[k++] = c; ix[k++] = d;
        }
        vertices = v;
        indices = ix;
    }

    private void CreateSphere() => CreateParametric(32, 20,
        (u, v) => new Vector3(
            (float)(Math.Sin(v * Math.PI) * Math.Cos(u * MathHelper.TwoPi)),
            (float)Math.Cos(v * Math.PI),
            (float)(Math.Sin(v * Math.PI) * Math.Sin(u * MathHelper.TwoPi))) * 1.35f,
        (u, v) => new Vector3(
            (float)(Math.Sin(v * Math.PI) * Math.Cos(u * MathHelper.TwoPi)),
            (float)Math.Cos(v * Math.PI),
            (float)(Math.Sin(v * Math.PI) * Math.Sin(u * MathHelper.TwoPi))));

    private void CreatePlane() => CreateParametric(12, 12,
        (u, v) => new Vector3((u - 0.5f) * 3f, 0f, (v - 0.5f) * 3f),
        (u, v) => Vector3.Up);

    private void CreateTorus() => CreateParametric(40, 20,
        (u, v) => new Vector3(
            (float)((1.15 + 0.42 * Math.Cos(v * MathHelper.TwoPi)) * Math.Cos(u * MathHelper.TwoPi)),
            (float)(0.42 * Math.Sin(v * MathHelper.TwoPi)),
            (float)((1.15 + 0.42 * Math.Cos(v * MathHelper.TwoPi)) * Math.Sin(u * MathHelper.TwoPi))),
        (u, v) => new Vector3(
            (float)(Math.Cos(v * MathHelper.TwoPi) * Math.Cos(u * MathHelper.TwoPi)),
            (float)Math.Sin(v * MathHelper.TwoPi),
            (float)(Math.Cos(v * MathHelper.TwoPi) * Math.Sin(u * MathHelper.TwoPi))));

    private void LogLighting()
    {
        Console.WriteLine($"Light position={lightPosition}, angle={coneAngle:F2}, strength={lightStrength:F2}, ambient={ambient:F2}, decay={coneDecay:F2}");
    }

    protected override void Update(GameTime gameTime)
    {
        var keys = Keyboard.GetState();
        if (keys.IsKeyDown(Keys.Escape)) Exit();
        bool e = keys.IsKeyDown(Keys.E);
        if (e && !previousE)
        {
            if (!shaderAllowed)
                Console.Error.WriteLine("Recovered shader blocked: " + safetyReason);
            else
            {
                useRecoveredEffect = !useRecoveredEffect;
                warned = false;
                Console.WriteLine("Recovered shader: " + useRecoveredEffect + "; " + safetyReason);
            }
        }
        previousE = e;
        if (e && !previousKeys.IsKeyDown(Keys.E)) UpdateTitle();
        bool space = keys.IsKeyDown(Keys.Space);
        if (space && !previousSpace) rotate = !rotate;
        previousSpace = space;
        bool t = keys.IsKeyDown(Keys.T);
        if (t && !previousT && effect.Techniques.Count > 0)
        {
            techniqueIndex = (techniqueIndex + 1) % effect.Techniques.Count;
            Console.WriteLine("Technique: " + effect.Techniques[techniqueIndex].Name);
        }
        previousT = t;
        bool pressed(Keys key) => keys.IsKeyDown(key) && !previousKeys.IsKeyDown(key);
        for (int i = 0; i < 4; i++)
        {
            Keys key = i switch { 0 => Keys.D1, 1 => Keys.D2, 2 => Keys.D3, _ => Keys.D4 };
            if (pressed(key)) SetModel(i);
        }
        bool lightingChanged = false;
        float move = (float)gameTime.ElapsedGameTime.TotalSeconds * 2f;
        if (keys.IsKeyDown(Keys.Left)) { lightPosition.X -= move; lightingChanged = true; }
        if (keys.IsKeyDown(Keys.Right)) { lightPosition.X += move; lightingChanged = true; }
        if (keys.IsKeyDown(Keys.Up)) { lightPosition.Z -= move; lightingChanged = true; }
        if (keys.IsKeyDown(Keys.Down)) { lightPosition.Z += move; lightingChanged = true; }
        if (keys.IsKeyDown(Keys.PageUp)) { lightPosition.Y += move; lightingChanged = true; }
        if (keys.IsKeyDown(Keys.PageDown)) { lightPosition.Y -= move; lightingChanged = true; }
        if (pressed(Keys.OemOpenBrackets)) { coneAngle = MathHelper.Clamp(coneAngle - 0.1f, 0.05f, 3f); lightingChanged = true; }
        if (pressed(Keys.OemCloseBrackets)) { coneAngle = MathHelper.Clamp(coneAngle + 0.1f, 0.05f, 3f); lightingChanged = true; }
        if (pressed(Keys.OemMinus) || pressed(Keys.Subtract)) { lightStrength = Math.Max(0, lightStrength - 0.25f); lightingChanged = true; }
        if (pressed(Keys.OemPlus) || pressed(Keys.Add)) { lightStrength = Math.Min(20f, lightStrength + 0.25f); lightingChanged = true; }
        if (pressed(Keys.OemComma)) { ambient = Math.Max(0, ambient - 0.05f); lightingChanged = true; }
        if (pressed(Keys.OemPeriod)) { ambient = Math.Min(1f, ambient + 0.05f); lightingChanged = true; }
        if (pressed(Keys.OemSemicolon)) { coneDecay = Math.Max(0, coneDecay - 0.1f); lightingChanged = true; }
        if (pressed(Keys.OemQuotes)) { coneDecay = Math.Min(10f, coneDecay + 0.1f); lightingChanged = true; }
        if (pressed(Keys.R)) { lightPosition = new Vector3(2.5f, 4f, 3f); ambient = 0.25f; coneAngle = 0.7f; coneDecay = 1f; lightStrength = 2f; lightingChanged = true; }
        if (lightingChanged && (pressed(Keys.Left) || pressed(Keys.Right) || pressed(Keys.Up) || pressed(Keys.Down) || pressed(Keys.PageUp) || pressed(Keys.PageDown) || pressed(Keys.R) || pressed(Keys.OemOpenBrackets) || pressed(Keys.OemCloseBrackets) || pressed(Keys.OemMinus) || pressed(Keys.OemPlus) || pressed(Keys.OemComma) || pressed(Keys.OemPeriod) || pressed(Keys.OemSemicolon) || pressed(Keys.OemQuotes))) LogLighting();
        previousKeys = keys;
        var mouse = Mouse.GetState();
        if (mouse.LeftButton == ButtonState.Pressed && previousMouse.LeftButton == ButtonState.Pressed)
        {
            yaw += (mouse.X - previousMouse.X) * 0.008f;
            pitch = MathHelper.Clamp(pitch + (mouse.Y - previousMouse.Y) * 0.008f, -1.45f, 1.45f);
        }
        distance = MathHelper.Clamp(distance - (mouse.ScrollWheelValue - previousMouse.ScrollWheelValue) * 0.003f, 2.5f, 20f);
        previousMouse = mouse;
        if (rotate) angle += (float)gameTime.ElapsedGameTime.TotalSeconds * 0.45f;
        base.Update(gameTime);
    }

    private void SetMatrix(string name, Matrix value)
    {
        var p = effect.Parameters[name];
        if (p != null && p.ParameterType == EffectParameterType.Single && p.ParameterClass == EffectParameterClass.Matrix)
            p.SetValue(value);
    }
    private void SetFloat(string name, float value)
    {
        var p = effect.Parameters[name];
        if (p != null && p.ParameterType == EffectParameterType.Single && p.ParameterClass == EffectParameterClass.Scalar)
            p.SetValue(value);
    }
    private void SetVector3(string name, Vector3 value)
    {
        var p = effect.Parameters[name];
        if (p != null && p.ParameterType == EffectParameterType.Single && p.ParameterClass == EffectParameterClass.Vector)
        {
            // A recovered vector may be float3 or float4. Match the declared column count.
            if (p.ColumnCount == 3) p.SetValue(value);
            else if (p.ColumnCount == 4) p.SetValue(new Vector4(value, 1f));
        }
    }
    private void ApplyRecoveredParameters(Matrix world, Matrix view, Matrix projection)
    {
        foreach (string n in new[] { "world", "World", "xWorld", "WorldMatrix" }) SetMatrix(n, world);
        foreach (string n in new[] { "view", "View", "xView", "ViewMatrix" }) SetMatrix(n, view);
        foreach (string n in new[] { "projection", "Projection", "xProjection", "ProjectionMatrix" }) SetMatrix(n, projection);
        SetMatrix("WorldViewProjection", world * view * projection);
        SetMatrix("xWorldViewProjection", world * view * projection);
        SetFloat("xAmbient", ambient);
        SetFloat("xConeAngle", coneAngle);
        SetFloat("xConeDecay", coneDecay);
        SetFloat("xLightStrength", lightStrength);
        SetVector3("xLightPosition", lightPosition);
        SetVector3("xConeDirection", Vector3.Normalize(lightPosition.LengthSquared() < 0.0001f ? new Vector3(0f, -1f, 0f) : -lightPosition));
    }

    protected override void Draw(GameTime gameTime)
    {
        GraphicsDevice.Clear(new Color(20, 25, 36));
        GraphicsDevice.DepthStencilState = DepthStencilState.Default;
        GraphicsDevice.BlendState = BlendState.Opaque;
        GraphicsDevice.RasterizerState = RasterizerState.CullNone;
        var world = Matrix.CreateRotationY(angle) * Matrix.CreateRotationX(0.2f);
        var eye = new Vector3((float)(Math.Sin(yaw) * Math.Cos(pitch)), (float)Math.Sin(pitch), (float)(Math.Cos(yaw) * Math.Cos(pitch))) * distance;
        var view = Matrix.CreateLookAt(eye, Vector3.Zero, Vector3.Up);
        var projection = Matrix.CreatePerspectiveFieldOfView(MathHelper.PiOver4,
            GraphicsDevice.Viewport.AspectRatio, 0.1f, 100f);
        basic.World = world;
        basic.View = view;
        basic.Projection = projection;
        Effect active = basic;
        if (useRecoveredEffect && shaderAllowed)
        {
            try
            {
                effect.CurrentTechnique = effect.Techniques[techniqueIndex];
                ApplyRecoveredParameters(world, view, projection);
                active = effect;
            }
            catch (Exception ex)
            {
                if (!warned) Console.Error.WriteLine("Shader setup failed, using BasicEffect: " + ex.Message);
                warned = true;
                useRecoveredEffect = false;
            }
        }
        try
        {
            foreach (EffectPass pass in active.CurrentTechnique.Passes)
            {
                pass.Apply();
                GraphicsDevice.DrawUserIndexedPrimitives(PrimitiveType.TriangleList,
                    vertices, 0, vertices.Length, indices, 0, indices.Length / 3);
            }
        }
        catch (Exception ex) when (active == effect)
        {
            if (!warned) Console.Error.WriteLine("Recovered shader cannot draw this mesh; falling back to BasicEffect: " + ex);
            warned = true;
            useRecoveredEffect = false;
            UpdateTitle();
            foreach (EffectPass pass in basic.CurrentTechnique.Passes)
            {
                pass.Apply();
                GraphicsDevice.DrawUserIndexedPrimitives(PrimitiveType.TriangleList,
                    vertices, 0, vertices.Length, indices, 0, indices.Length / 3);
            }
        }
        base.Draw(gameTime);
    }

    protected override void UnloadContent()
    {
        effect?.Dispose();
        basic?.Dispose();
        base.UnloadContent();
    }
}
