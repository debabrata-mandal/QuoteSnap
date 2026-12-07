using System.Globalization;
using System.Windows;
using System.Windows.Media;
using QuoteSnap.Desktop.Services;

namespace QuoteSnap.Desktop.Controls;

/// <summary>
/// A backdrop that shows the day's mood in the theme's colours. On a green day rupee coins, notes and sparkles rain down in the gain colour;
/// on a red day notes drift down burning, throwing off embers and smoke in the theme's warning and loss colours; when flat a few accent coins fall.
/// It's light below a 0.5% move, high up to 1% and heavy beyond. Nothing shows without a <see cref="Change"/>, while hidden or when Windows animations are turned off.
/// </summary>
public sealed class MoneyRain : FrameworkElement
{
    private const int MaxFalling = 130;
    private const int MaxParticles = 360;
    private const double CoinRadius = 9;
    private const double NoteWidth = 28;
    private const double NoteHeight = 15;

    public static readonly DependencyProperty ChangeProperty =
        DependencyProperty.Register(nameof(Change), typeof(decimal?), typeof(MoneyRain), new PropertyMetadata(null, (d, _) => ((MoneyRain)d).Recolour()));

    private static readonly Geometry SparkleShape = Geometry.Parse("M0,-7 Q0.9,-0.9 7,0 Q0.9,0.9 0,7 Q-0.9,0.9 -7,0 Q-0.9,-0.9 0,-7Z");
    private static readonly Geometry FlameShape = Geometry.Parse("M0,0 C-6,-1 -6.5,-8 0,-16 C6.5,-8 6,-1 0,0Z");

    private readonly List<Particle> _particles = [];
    private readonly DrawingGroup _drawing = new();
    private readonly Dictionary<Role, Look> _looks = [];
    private Fire? _fire;
    private TimeSpan _lastFrame;
    private double _spawnDue;
    private bool _running;

    public MoneyRain()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        Loaded += (_, _) => UpdateRunning();
        Unloaded += (_, _) => UpdateRunning();
        IsVisibleChanged += (_, _) => UpdateRunning();
    }

    /// <summary>Today's estimated change in percent; null shows nothing.</summary>
    public decimal? Change
    {
        get => (decimal?)GetValue(ChangeProperty);
        set => SetValue(ChangeProperty, value);
    }

    private Mood Today => Change is not { } change ? Mood.None : Math.Round(change, 2) switch { > 0 => Mood.Gain, < 0 => Mood.Loss, _ => Mood.Flat };

    protected override void OnRender(DrawingContext dc) => dc.DrawDrawing(_drawing);

    private void UpdateRunning()
    {
        bool run = IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation;
        if (run == _running)
            return;

        _running = run;
        if (run)
        {
            Recolour();
            _lastFrame = TimeSpan.Zero;
            CompositionTarget.Rendering += OnFrame;
            ThemeManager.Changed += OnThemeChanged;
        }
        else
        {
            CompositionTarget.Rendering -= OnFrame;
            ThemeManager.Changed -= OnThemeChanged;
            _particles.Clear();
            _drawing.Children.Clear();
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e) => Recolour();

    private void OnFrame(object? sender, EventArgs e)
    {
        TimeSpan now = e is RenderingEventArgs rendering ? rendering.RenderingTime : TimeSpan.Zero;
        if (now == _lastFrame)
            return;

        double dt = _lastFrame == TimeSpan.Zero ? 0 : Math.Min((now - _lastFrame).TotalSeconds, 0.05);
        _lastFrame = now;
        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 1 || height < 1 || _fire is not { } fire)
            return;

        Mood mood = Today;
        double rate = Rate(mood) * width / 1000;
        if (_particles.Count == 0 && rate > 0)
        {
            // As many as would be on screen once it's running: a burning note lasts about 9 s, the rest cross the page at about 60 px/s.
            double perScreen = rate * (mood == Mood.Loss ? 9 : height / 60);
            for (int i = 0; i < perScreen; i++)
                Spawn(mood, width, Random.Shared.NextDouble() * height, true);
        }

        _spawnDue += rate * dt;
        while (_spawnDue >= 1)
        {
            _spawnDue--;
            Spawn(mood, width, -24, false);
        }

        using DrawingContext dc = _drawing.Open();
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            Particle p = _particles[i];
            p.Age += dt;
            if (!Move(p, dt, height))
            {
                _particles.RemoveAt(i);
                continue;
            }

            Draw(dc, p, height, fire);
        }
    }

    /// <summary>
    /// Falling particles a second per 1000 px of width: light below a 0.5% move, high up to 1%, heavy beyond.
    /// Burning notes come far less often, as each one is busier and lingers.
    /// </summary>
    private double Rate(Mood mood)
    {
        double move = Math.Abs((double)(Change ?? 0));
        double intensity = move switch { < 0.5 => 1, <= 1 => 2, _ => 3.5 };
        return mood switch
        {
            Mood.Gain => 1.2 * intensity,
            Mood.Loss => 0.3 * intensity,
            Mood.Flat => 0.8,
            _ => 0,
        };
    }

    /// <summary>Moves a particle on; false once it has gone.</summary>
    private bool Move(Particle p, double dt, double height)
    {
        switch (p.Kind)
        {
            case Kind.Ember:
            case Kind.Smoke:
                p.Y -= p.Speed * dt;
                p.X += Math.Sin(p.Age * p.SwayRate + p.SwayPhase) * p.Sway * dt;
                return p.Age < p.Life;
            case Kind.BurningNote:
                p.Y += p.Speed * dt;
                p.Spin += p.SpinRate * dt;
                if (p.Age < p.BurnStart)
                    return p.Y < height + 30;

                p.Burn += dt / p.BurnTime;
                (double lineX, double lineY) = BurnLine(p);
                p.EmberDue += dt * 9 * p.Scale;
                while (p.EmberDue >= 1)
                {
                    p.EmberDue--;
                    AddEmber(lineX + (Random.Shared.NextDouble() - 0.5) * NoteWidth * p.Scale, lineY);
                }

                if (p.Burn < 1)
                    return p.Y < height + 30;

                for (int i = 0; i < 2; i++)
                    AddSmoke(lineX + (Random.Shared.NextDouble() - 0.5) * 12, lineY);
                for (int i = 0; i < 6; i++)
                    AddEmber(lineX + (Random.Shared.NextDouble() - 0.5) * NoteWidth * p.Scale, lineY);
                return false;
            default:
                p.Y += p.Speed * dt;
                p.Spin += p.SpinRate * dt;
                return p.Y < height + 30;
        }
    }

    private double Fade(Particle p, double height)
    {
        double fadeIn = Math.Clamp((p.Y + 24) / 48, 0, 1);
        double fadeOut = Math.Clamp((height - p.Y) / (height * 0.15), 0, 1);
        return fadeIn * fadeOut;
    }

    private static double SwayX(Particle p) => p.X + Math.Sin(p.Age * p.SwayRate + p.SwayPhase) * p.Sway;

    /// <summary>Where the flames are: the note's unburnt top edge, creeping down as it burns away.</summary>
    private static (double X, double Y) BurnLine(Particle p) => (SwayX(p), p.Y + (-NoteHeight / 2 + NoteHeight * Math.Clamp(p.Burn, 0, 1)) * p.Scale);

    private void Spawn(Mood mood, double width, double y, bool prewarm)
    {
        if (_particles.Count(p => p.Kind is not (Kind.Ember or Kind.Smoke)) >= MaxFalling || _particles.Count >= MaxParticles)
            return;

        double roll = Random.Shared.NextDouble();
        double depth = 0.75 + Random.Shared.NextDouble() * 0.75;
        double tone = Random.Shared.NextDouble();
        Particle p = new()
        {
            X = Random.Shared.NextDouble() * width,
            Y = y,
            Scale = depth,
            Opacity = (ThemeManager.IsDark ? 0.2 : 0.16) + depth * 0.26,
            Sway = 4 + Random.Shared.NextDouble() * 12,
            SwayRate = 0.5 + Random.Shared.NextDouble() * 1.1,
            SwayPhase = Random.Shared.NextDouble() * Math.Tau,
            Spin = Random.Shared.NextDouble() * Math.Tau,
            SpinRate = (Random.Shared.NextDouble() - 0.5) * 5,
        };

        if (mood == Mood.Loss)
        {
            p.Kind = Kind.BurningNote;
            p.Role = tone < 0.6 ? Role.Accent : Role.AccentAlt;
            p.Scale = 1.1 + Random.Shared.NextDouble() * 0.6;
            p.Opacity = (ThemeManager.IsDark ? 0.42 : 0.36) + depth * 0.22;
            p.Speed = (16 + Random.Shared.NextDouble() * 14) * depth;
            p.SpinRate *= 0.4;
            p.BurnStart = prewarm ? 0 : 0.5 + Random.Shared.NextDouble() * 2.5;
            p.BurnTime = 5 + Random.Shared.NextDouble() * 4;
            p.Burn = prewarm ? Random.Shared.NextDouble() * 0.5 : 0;
        }
        else
        {
            p.Kind = mood == Mood.Gain && roll < 0.16 ? Kind.Sparkle : roll < 0.62 ? Kind.Coin : Kind.Note;
            p.Role = mood == Mood.Flat ? (tone < 0.6 ? Role.Accent : Role.AccentAlt) : tone < 0.72 ? Role.Tone : tone < 0.9 ? Role.Accent : Role.AccentAlt;
            p.Speed = (38 + Random.Shared.NextDouble() * 36) * depth;
        }
        _particles.Add(p);
    }

    private void AddEmber(double x, double y)
    {
        if (_particles.Count >= MaxParticles)
            return;

        _particles.Add(new Particle
        {
            Kind = Kind.Ember,
            X = x,
            Y = y,
            Scale = 0.6 + Random.Shared.NextDouble() * 0.8,
            Speed = 25 + Random.Shared.NextDouble() * 40,
            Sway = 10 + Random.Shared.NextDouble() * 25,
            SwayRate = 2 + Random.Shared.NextDouble() * 4,
            SwayPhase = Random.Shared.NextDouble() * Math.Tau,
            Life = 0.7 + Random.Shared.NextDouble() * 1.2,
            Opacity = 0.9,
        });
    }

    private void AddSmoke(double x, double y)
    {
        if (_particles.Count >= MaxParticles)
            return;

        _particles.Add(new Particle
        {
            Kind = Kind.Smoke,
            X = x,
            Y = y,
            Scale = 0.8 + Random.Shared.NextDouble() * 0.6,
            Speed = 10 + Random.Shared.NextDouble() * 12,
            Sway = 6 + Random.Shared.NextDouble() * 8,
            SwayRate = 0.8 + Random.Shared.NextDouble(),
            SwayPhase = Random.Shared.NextDouble() * Math.Tau,
            Life = 2 + Random.Shared.NextDouble() * 1.4,
            Opacity = ThemeManager.IsDark ? 0.45 : 0.25,
        });
    }

    private void Draw(DrawingContext dc, Particle p, double height, Fire fire)
    {
        switch (p.Kind)
        {
            case Kind.Ember:
                DrawEmber(dc, p, fire);
                return;
            case Kind.Smoke:
                DrawSmoke(dc, p, fire);
                return;
            case Kind.BurningNote:
                DrawBurningNote(dc, p, Fade(p, height), fire);
                return;
        }

        Look look = _looks[p.Role];
        dc.PushOpacity(Fade(p, height) * p.Opacity);
        dc.PushTransform(new TranslateTransform(SwayX(p), p.Y));
        switch (p.Kind)
        {
            case Kind.Coin:
                // A coin turning over: squeeze it sideways as it spins.
                double turn = Math.Cos(p.Spin);
                dc.PushTransform(new ScaleTransform(p.Scale * Math.Max(Math.Abs(turn), 0.12), p.Scale));
                dc.DrawEllipse(look.CoinFill, look.Edge, new Point(), CoinRadius, CoinRadius);
                dc.DrawEllipse(null, look.InnerEdge, new Point(), CoinRadius - 2.4, CoinRadius - 2.4);
                if (Math.Abs(turn) > 0.35)
                    dc.DrawText(look.CoinGlyph, new Point(-look.CoinGlyph.Width / 2, -look.CoinGlyph.Height / 2));
                dc.Pop();
                break;
            case Kind.Note:
                dc.PushTransform(new RotateTransform(Math.Sin(p.Spin) * 28));
                dc.PushTransform(new ScaleTransform(p.Scale, p.Scale * Math.Max(Math.Abs(Math.Cos(p.Spin * 0.7)), 0.3)));
                DrawNote(dc, look, NoteHeight);
                dc.Pop();
                dc.Pop();
                break;
            case Kind.Sparkle:
                double twinkle = 0.55 + 0.45 * Math.Sin(p.Age * 5 + p.SwayPhase);
                dc.PushTransform(new ScaleTransform(p.Scale * twinkle, p.Scale * twinkle));
                dc.DrawGeometry(look.Sparkle, null, SparkleShape);
                dc.Pop();
                break;
        }
        dc.Pop();
        dc.Pop();
    }

    private static void DrawNote(DrawingContext dc, Look look, double height)
    {
        dc.DrawRoundedRectangle(look.NoteFill, look.Edge, new Rect(-NoteWidth / 2, -NoteHeight / 2, NoteWidth, height), 2.5, 2.5);
        dc.DrawRoundedRectangle(null, look.InnerEdge, new Rect(-NoteWidth / 2 + 2, -NoteHeight / 2 + 2, NoteWidth - 4, Math.Max(height - 4, 0)), 1.5, 1.5);
        dc.DrawText(look.NoteGlyph, new Point(-look.NoteGlyph.Width / 2, -look.NoteGlyph.Height / 2));
    }

    // The note is drawn upright apart from a gentle rock, so the flames along its burning top edge always lick upwards while the rest of it stays in view.
    private void DrawBurningNote(DrawingContext dc, Particle p, double fade, Fire fire)
    {
        Look look = _looks[p.Role];
        double burn = Math.Clamp(p.Burn, 0, 1);
        double edge = -NoteHeight / 2 + NoteHeight * burn;
        bool alight = p.Age >= p.BurnStart;
        dc.PushTransform(new TranslateTransform(SwayX(p), p.Y));
        dc.PushTransform(new RotateTransform(Math.Sin(p.Spin) * 12));
        dc.PushTransform(new ScaleTransform(p.Scale, p.Scale));

        dc.PushOpacity(fade * p.Opacity);
        dc.PushClip(new RectangleGeometry(new Rect(-NoteWidth / 2 - 2, edge, NoteWidth + 4, NoteHeight / 2 - edge + 2)));
        DrawNote(dc, look, NoteHeight);
        if (alight)
            dc.DrawRectangle(fire.Char, null, new Rect(-NoteWidth / 2, edge, NoteWidth, 4));
        dc.Pop();
        dc.Pop();

        if (alight)
        {
            // Flames grow in as the note catches and die down as the last of it goes.
            double strength = Math.Min(burn / 0.1, 1) * Math.Min((1 - burn) / 0.12 + 0.2, 1);
            dc.PushOpacity(Math.Min(fade * strength * (ThemeManager.IsDark ? 0.95 : 0.9), 1));
            dc.DrawEllipse(fire.Glow, null, new Point(0, edge - 3), NoteWidth * 0.7, 8);
            for (int i = 0; i < 3; i++)
            {
                double phase = p.SwayPhase * (i + 1);
                double size = i == 1 ? 1 : 0.62 + 0.12 * Math.Sin(phase);
                double width = size * (0.85 + 0.15 * Math.Sin(p.Age * (9 + i * 3.1) + phase));
                double tall = size * (0.7 + 0.35 * Math.Sin(p.Age * (13 + i * 2.7) + phase * 1.3));
                double offset = (i - 1) * NoteWidth * 0.28 + Math.Sin(phase) * 2;
                dc.PushTransform(new TranslateTransform(offset, edge + 1.5));
                dc.PushTransform(new SkewTransform(Math.Sin(p.Age * 3.2 + phase) * 12, 0));
                dc.PushTransform(new ScaleTransform(width, tall));
                dc.DrawGeometry(fire.Flame, null, FlameShape);
                dc.Pop();
                dc.Pop();
                dc.Pop();
            }
            dc.Pop();
        }
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    private static void DrawEmber(DrawingContext dc, Particle p, Fire fire)
    {
        double life = p.Age / p.Life;
        double flicker = 0.7 + 0.3 * Math.Sin(p.Age * 18 + p.SwayPhase);
        dc.PushOpacity(p.Opacity * (1 - life) * flicker);
        dc.DrawEllipse(fire.EmberGlow, null, new Point(p.X, p.Y), 4.5 * p.Scale, 4.5 * p.Scale);
        dc.DrawEllipse(fire.EmberCore, null, new Point(p.X, p.Y), 1.2 * p.Scale, 1.2 * p.Scale);
        dc.Pop();
    }

    private static void DrawSmoke(DrawingContext dc, Particle p, Fire fire)
    {
        double life = p.Age / p.Life;
        double radius = (6 + 18 * life) * p.Scale;
        dc.PushOpacity(p.Opacity * Math.Sin(Math.PI * life));
        dc.DrawEllipse(fire.Smoke, null, new Point(p.X, p.Y), radius, radius);
        dc.Pop();
    }

    /// <summary>Picks the theme's colours again, for a theme change or when the day turns from a gain to a loss.</summary>
    private void Recolour()
    {
        if (!IsLoaded)
            return;

        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        Color tone = Theme(Today switch { Mood.Gain => "SuccessColor", Mood.Loss => "DangerColor", _ => "AccentColor" });
        _looks[Role.Tone] = Look.For(tone, pixelsPerDip);
        _looks[Role.Accent] = Look.For(Theme("AccentColor"), pixelsPerDip);
        _looks[Role.AccentAlt] = Look.For(Theme("AccentAltColor"), pixelsPerDip);
        _fire = Fire.For(Theme("WarningColor"), Theme("DangerColor"), Theme("TextMutedColor"));
    }

    private static Color Theme(string key) => Application.Current.TryFindResource(key) is Color color ? color : Colors.Gray;

    private static Color Mix(Color from, Color to, double amount) =>
        Color.FromRgb((byte)(from.R + (to.R - from.R) * amount), (byte)(from.G + (to.G - from.G) * amount), (byte)(from.B + (to.B - from.B) * amount));

    private static Color Alpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private enum Mood { None, Flat, Gain, Loss }

    private enum Kind { Coin, Note, Sparkle, BurningNote, Ember, Smoke }

    private enum Role { Tone, Accent, AccentAlt }

    private sealed class Particle
    {
        public Kind Kind;
        public Role Role;
        public double X;
        public double Y;
        public double Scale;
        public double Speed;
        public double Opacity;
        public double Sway;
        public double SwayRate;
        public double SwayPhase;
        public double Spin;
        public double SpinRate;
        public double Age;
        public double Life;
        public double BurnStart;
        public double BurnTime;
        public double Burn;
        public double EmberDue;
    }

    private sealed record Look(Brush CoinFill, Brush NoteFill, Pen Edge, Pen InnerEdge, Brush Sparkle, FormattedText CoinGlyph, FormattedText NoteGlyph)
    {
        private static readonly Typeface GlyphFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        public static Look For(Color color, double pixelsPerDip)
        {
            Color light = Mix(color, Colors.White, 0.45);
            Color dark = Mix(color, Colors.Black, 0.45);
            Brush ink = Frozen(new SolidColorBrush(dark));
            return new Look(
                Frozen(new RadialGradientBrush(light, color) { GradientOrigin = new Point(0.35, 0.3) }),
                Frozen(new LinearGradientBrush(Alpha(light, 230), Alpha(color, 200), 30)),
                Frozen(new Pen(Frozen(new SolidColorBrush(light)), 1)),
                Frozen(new Pen(Frozen(new SolidColorBrush(Alpha(dark, 150))), 0.7)),
                Frozen(new SolidColorBrush(light)),
                Glyph(ink, 10.5, pixelsPerDip),
                Glyph(ink, 10, pixelsPerDip));
        }

        private static FormattedText Glyph(Brush brush, double size, double pixelsPerDip) =>
            new("₹", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, GlyphFace, size, brush, pixelsPerDip);
    }

    /// <summary>Flames from the theme's warning colour with a white-hot core, burning out into its loss colour.</summary>
    private sealed record Fire(Brush Flame, Brush Glow, Brush Char, Brush EmberCore, Brush EmberGlow, Brush Smoke)
    {
        public static Fire For(Color warning, Color danger, Color smoke)
        {
            Color hot = Mix(warning, Colors.White, 0.65);
            RadialGradientBrush flame = new() { GradientOrigin = new Point(0.5, 0.95), Center = new Point(0.5, 0.75), RadiusX = 0.65, RadiusY = 0.85 };
            flame.GradientStops.Add(new GradientStop(hot, 0));
            flame.GradientStops.Add(new GradientStop(warning, 0.35));
            flame.GradientStops.Add(new GradientStop(Alpha(danger, 220), 0.75));
            flame.GradientStops.Add(new GradientStop(Alpha(danger, 0), 1));
            RadialGradientBrush glow = new();
            glow.GradientStops.Add(new GradientStop(Alpha(warning, 150), 0));
            glow.GradientStops.Add(new GradientStop(Alpha(danger, 60), 0.55));
            glow.GradientStops.Add(new GradientStop(Alpha(danger, 0), 1));
            return new Fire(
                Frozen(flame),
                Frozen(glow),
                Frozen(new LinearGradientBrush(Color.FromArgb(230, 30, 16, 8), Color.FromArgb(0, 30, 16, 8), 90)),
                Frozen(new SolidColorBrush(hot)),
                Frozen(new RadialGradientBrush(Alpha(warning, 170), Alpha(danger, 0))),
                Frozen(new RadialGradientBrush(Alpha(smoke, 90), Alpha(smoke, 0))));
        }
    }
}
