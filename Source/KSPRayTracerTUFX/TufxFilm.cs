// From Keystone 0.13.2 by Ishiaki, licensed CC BY 4.0: https://github.com/IshiakiZ/ksp-keystone
// Changed for KSPRayTracer: namespaces, file paths, settings and start-up (see NaturalLight/Loader.cs).
using System.Collections.Generic;
using KSPRayTracer.NaturalLight.Keystone;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

[assembly: System.Reflection.AssemblyVersion("0.90.0.0")]
[assembly: KSPAssembly("KSPRayTracerTUFX", 0, 90)]
[assembly: KSPAssemblyDependency("KSPRayTracer", 0, 90)]
[assembly: KSPAssemblyDependency("TUFX", 1, 1)]

namespace KSPRayTracerTUFX
{
    /// <summary>(KSPRayTracer) Hands the film look to TUFX. A library of its own, so that the mod loads without TUFX too.</summary>
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public sealed class TufxAtStart : MonoBehaviour
    {
        void Awake()
        {
            if (!(Film.Other is TufxFilm)) Film.Other = new TufxFilm();
            Destroy(gameObject);
        }
    }

    /// <summary>
    /// Keystone's film (see Keystone.Film) done by the TUFX mod: Unity's own post-processing has an exposure,
    /// a film curve, contrast and colour, a glow round what is bright, the darkening of creases and
    /// colour fringes.
    ///
    /// Like the lens, it is a layer of settings of its own on top of whatever TUFX profile is in use, and
    /// touches only what it has been asked for: where a grade asks for no glow, the profile's own stays.
    /// Whether the picture is kept with more than white in it is the profile's to say ("hdr"), and TUFX's
    /// own profiles do; where one does not, there is nothing brighter than white to bring back, and only
    /// contrast, colour and a rough brightness are done.
    /// </summary>
    public sealed class TufxFilm : IFilm
    {
        public string Name => "TUFX";
        public bool Works => true;
        public string Why => "";

        PostProcessVolume volume;
        PostProcessProfile profile;
        ColorGrading grading;
        Bloom glow;
        AmbientOcclusion nooks;
        ChromaticAberration fringe;
        Grain grain;
        bool tones;

        // (the game's main camera, looked for once a second: Camera.main searches the scene by tag every time it is asked)
        Camera mainCam;
        float mainAt = -10f;

        public bool Wide
        {
            get
            {
                if (mainCam == null || Time.unscaledTime - mainAt > 1f) { mainCam = Camera.main; mainAt = Time.unscaledTime; }
                return mainCam != null && mainCam.allowHDR;
            }
        }


        // (The better kind of the darkening of creases needs a compute shader, which the game's OpenGL on a Mac has not got. And it
        // is no use where the game draws with two cameras (OpenGL anywhere; Direct3D's depths run backwards and it has the one): it
        // cannot tell what the near camera left empty from a wall at the end of that camera's 400 m, so it darkened the foot of
        // that wall like a crease, the far ground and the low sky, by two fifths at the near ground's edge and less and less for
        // some 190 rows up. In fog, where the two cameras' parts should be one colour, that was a dark band with a ruled edge
        // across the whole picture (the owner's black line, 2026-10-28; this PC's OpenGL). The other kind leaves alone what the
        // camera did not draw, so past 400 m nothing is darkened, as on a Mac.)
        static bool Better
        {
            get
            {
                return SystemInfo.supportsComputeShaders && SystemInfo.usesReversedZBuffer;
            }
        }

        // (since Keystone 0.9.0: what was last set, to set it again only when something has changed)
        Grade given;
        bool givenWide, haveGiven;
        int givenAt;

        public void Use(Grade g)
        {
            if (volume == null) { Begin(); haveGiven = false; }
            bool wide = Wide;
            // (Setting every one of the post-processing's values cost 36-40 µs a frame, the most of Keystone's own work, and a
            // look held steady asks for the same every frame: so they are set again only when something has changed, or a
            // second has gone by. The ground's facing, for the creases' darkening, is kept up every frame: cameras come and go.)
            if (haveGiven && wide == givenWide && Time.frameCount - givenAt < 60 && Same(g, given))
            {
                return;
            }
            given = g; givenWide = wide; givenAt = Time.frameCount; haveGiven = true;
            // Two tones are done with a curve for each of red, green and blue, which Unity's grading only has when it is
            // not keeping more than white: so for as long as two tones are asked for, the picture is graded the plain way
            // (no film curve, and a rough brightness in place of the exposure). Nothing that asks for two tones minds.
            bool twoTone = g.poster > 0.005f;
            bool full = wide && !twoTone;
            grading.gradingMode.Override(full ? GradingMode.HighDefinitionRange : GradingMode.LowDefinitionRange);
            grading.tonemapper.Override(!full || g.curve <= 0 ? Tonemapper.None : g.curve == 1 ? Tonemapper.Neutral : Tonemapper.ACES);
            grading.postExposure.Override(full ? g.exposure : 0f);
            grading.brightness.Override(full ? 0f : Mathf.Clamp(25f * g.exposure, -80f, 80f));
            grading.contrast.Override(Mathf.Clamp(100f * g.contrast, -100f, 100f));
            grading.saturation.Override(Mathf.Clamp(100f * g.colour, -100f, 100f));
            grading.temperature.Override(Mathf.Clamp(60f * g.warmth, -100f, 100f));
            grading.lift.Override(new Vector4(g.dark.r, g.dark.g, g.dark.b, 0f));
            grading.gain.Override(new Vector4(g.bright.r, g.bright.g, g.bright.b, 0f));
            if (twoTone)
            {
                Color low = g.negative ? g.inkBright : g.inkDark, high = g.negative ? g.inkDark : g.inkBright;
                float at = Mathf.Clamp(g.posterAt, 0.05f, 0.95f), half = Mathf.Lerp(0.5f, 0.012f, Mathf.Clamp01(g.poster));
                grading.redCurve.Override(Step(low.r, high.r, at, half));
                grading.greenCurve.Override(Step(low.g, high.g, at, half));
                grading.blueCurve.Override(Step(low.b, high.b, at, half));
                tones = true;
            }
            else if (tones)
            {
                grading.redCurve.overrideState = grading.greenCurve.overrideState = grading.blueCurve.overrideState = false;
                tones = false;
            }

            glow.active = g.glow > 0.005f;
            if (glow.active)
            {
                glow.intensity.Override(4f * g.glow);
                // (Unity takes the glow's threshold as a shown value and turns it into light itself, where the grade's is light already. Given
                // as it was until 2026-10-25, the threshold for an eye opened 2.2 stops in rain, 0.22, was 0.035 in the light: the whole of a grey
                // day glowed at full strength, a white fog over everything, and an overcast, a rain and a storm overhead all came out near white
                // (levels 220-236 of 255, where they are 70-105 with the eye shut). By day, at 1, the two are the same.)
                float from = Mathf.LinearToGammaSpace(g.glowFrom);
                glow.threshold.Override(Mathf.Max(0.1f, from));
                glow.softKnee.Override(0.3f);                                                 // (a wider knee than this puts a veil over everything that is merely light)
                glow.diffusion.Override(Mathf.Clamp(g.glowWide, 1f, 10f));
                glow.color.Override(g.glowTint);
            }

            nooks.active = g.nooks > 0.005f;
            if (nooks.active)
            {
                nooks.mode.Override(Better ? AmbientOcclusionMode.MultiScaleVolumetricObscurance : AmbientOcclusionMode.ScalableAmbientObscurance);
                nooks.intensity.Override(Better ? 1.1f * g.nooks : 2.6f * g.nooks);
                nooks.radius.Override(0.55f);
                nooks.quality.Override(AmbientOcclusionQuality.Low);
                nooks.thicknessModifier.Override(1.2f);
            }

            fringe.active = g.fringe > 0.005f;
            if (fringe.active) fringe.intensity.Override(0.12f * g.fringe);
            grain.active = g.grain > 0.005f;
            if (grain.active) { grain.intensity.Override(0.5f * g.grain); grain.size.Override(0.8f); }
        }

        /// <summary>A curve that is flat at one value, steep where the tones part, and flat at the other.</summary>
        static Spline Step(float low, float high, float at, float half)
        {
            float from = Mathf.Max(0f, at - half), to = Mathf.Min(1f, at + half), slope = (high - low) / Mathf.Max(to - from, 1e-3f);
            var curve = new AnimationCurve();
            if (from > 0.001f) curve.AddKey(new Keyframe(0f, low, 0f, 0f));
            curve.AddKey(new Keyframe(from, low, 0f, slope));
            curve.AddKey(new Keyframe(to, high, slope, 0f));
            if (to < 0.999f) curve.AddKey(new Keyframe(1f, high, 0f, 0f));
            return new Spline(curve, low, false, new Vector2(0f, 1f));
        }

        // (the darkening of creases without the compute shader has no ground to look at here: KSPRayTracer runs on Direct3D, which has it)
        void Begin()
        {
            // (one left behind by a copy of this that has since been replaced, in a development build, would go on being obeyed)
            GameObject left = GameObject.Find("KSPRayTracer film settings for TUFX");
            if (left != null) Object.Destroy(left);
            var holder = new GameObject("KSPRayTracer film settings for TUFX") { layer = 0 };      // (the layer TUFX has the game's cameras look for such settings on)
            Object.DontDestroyOnLoad(holder);
            volume = holder.AddComponent<PostProcessVolume>();
            volume.isGlobal = true;
            volume.priority = 40f;                                                        // over TUFX's own, under the lens's
            profile = ScriptableObject.CreateInstance<PostProcessProfile>();
            grading = Add<ColorGrading>();
            glow = Add<Bloom>();
            nooks = Add<AmbientOcclusion>();
            fringe = Add<ChromaticAberration>();
            grain = Add<Grain>();
            grain.colored.Override(false);
            grain.lumContrib.Override(0.6f);
            volume.sharedProfile = profile;
        }

        T Add<T>() where T : PostProcessEffectSettings
        {
            T one = profile.AddSettings<T>();
            one.enabled.Override(true);
            return one;
        }

        /// <summary>
        /// Whether two grades come to the same picture, to two thousandths (of a stop of exposure: a seventh of a percent of
        /// brightness, nothing anyone can see; an eye that follows the view asks for a little more or less every frame). Every
        /// field of Grade: one added there must be added here.
        /// </summary>
        static bool Same(in Grade a, in Grade b)
        {
            return a.byHand == b.byHand && a.curve == b.curve && a.negative == b.negative
                && Near(a.exposure, b.exposure) && Near(a.contrast, b.contrast) && Near(a.colour, b.colour) && Near(a.warmth, b.warmth)
                && Near(a.dark, b.dark) && Near(a.bright, b.bright) && Near(a.glow, b.glow) && Near(a.glowFrom, b.glowFrom) && Near(a.glowWide, b.glowWide)
                && Near(a.glowTint, b.glowTint) && Near(a.fringe, b.fringe)
                && Near(a.nooks, b.nooks) && Near(a.grain, b.grain)
                && Near(a.poster, b.poster) && Near(a.posterAt, b.posterAt) && Near(a.inkDark, b.inkDark) && Near(a.inkBright, b.inkBright);
        }

        static bool Near(float a, float b) => Mathf.Abs(a - b) < 2e-3f;
        static bool Near(Color a, Color b) => Near(a.r, b.r) && Near(a.g, b.g) && Near(a.b, b.b) && Near(a.a, b.a);

        public void Off()
        {
            haveGiven = false;
            if (volume != null) Object.Destroy(volume.gameObject);
            if (profile != null) Object.Destroy(profile);
            volume = null; profile = null;
        }
    }
}
