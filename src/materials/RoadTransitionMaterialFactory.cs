using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

/// <summary>
/// Builds the road appearance-transition material: two asphalt textures blended by one of the
/// shipped <c>trans0..2</c> alpha masks. Numeric material parameters are averaged so the patch
/// does not pop relative to either neighbour.
/// </summary>
public static class RoadTransitionMaterialFactory {
    static readonly Dictionary<(string Previous, string Current, int Mask, bool Flip), ShaderMaterial?> Cache = [];

    static Shader? _shader;
    static bool _shaderLoadFailed;

    public static ShaderMaterial? TryCreate(MatFile previous, MatFile current, int maskIndex, bool flip) {
        var key = (previous.matPath, current.matPath, maskIndex, flip);
        if (Cache.TryGetValue(key, out ShaderMaterial? cached)) {
            return cached;
        }

        ShaderMaterial? material = Create(previous, current, maskIndex, flip);
        Cache[key] = material;
        return material;
    }

    static ShaderMaterial? Create(MatFile previous, MatFile current, int maskIndex, bool flip) {
        Shader? shader = GetShader();
        if (shader == null) {
            return null;
        }

        Texture2D? previousTexture = CreateBaseTexture(previous);
        Texture2D? currentTexture = CreateBaseTexture(current);
        Texture2D? mask = RoadTransitionMasks.Get(maskIndex);
        if (previousTexture == null || currentTexture == null || mask == null) {
            CoreLog.Warn(
                $"road transition material skipped: prev={previous.matPath} curr={current.matPath} mask={maskIndex} " +
                $"(prevTex={previousTexture != null}, currTex={currentTexture != null}, mask={mask != null})");
            return null;
        }

        var previousSpec = MaterialSpec.FromMat(previous);
        var currentSpec = MaterialSpec.FromMat(current);
        float roughness = (previousSpec.Roughness + currentSpec.Roughness) * 0.5f;
        float specular = (previousSpec.SpecularAmount + currentSpec.SpecularAmount) * 0.5f;
        Color tint = AverageDiffuse(previousSpec.Diffuse, currentSpec.Diffuse);

        var material = new ShaderMaterial {
            ResourceName = $"{previous.matPath}|{current.matPath}|mask{maskIndex}|{(flip ? "flip" : "normal")}",
            Shader = shader,
        };
        material.SetShaderParameter("albedo_texture", flip ? currentTexture : previousTexture);
        material.SetShaderParameter("over_texture", flip ? previousTexture : currentTexture);
        material.SetShaderParameter("mask_texture", mask);
        material.SetShaderParameter("multi_texture_mode", 2);
        material.SetShaderParameter("use_over_texture", true);
        material.SetShaderParameter("use_mask_texture", true);
        material.SetShaderParameter("over_use_planar_uv", false);
        material.SetShaderParameter("use_planar_uv", false);
        material.SetShaderParameter("use_vertex_color", GraphicsSettings.UseVertexColor);
        material.SetShaderParameter("vertex_color_gain", 2.0f);
        material.SetShaderParameter("use_alpha_cutout", false);
        material.SetShaderParameter("albedo_tint", tint);
        material.SetShaderParameter("roughness", roughness);
        material.SetShaderParameter("specular_amount", specular);
        material.SetShaderParameter("metallic", 0.0f);

        if (OS.GetEnvironment("BUSDRIVER_ROAD_TRANSITION_DEBUG").Trim() is "1" or "true" or "yes") {
            CoreLog.Info(
                $"road transition material: prev={previous.matPath} curr={current.matPath} mask={maskIndex} " +
                $"flip={flip} roughness={roughness:F3} specular={specular:F3}");
        }

        return material;
    }

    static Shader? GetShader() {
        if (_shader != null || _shaderLoadFailed) {
            return _shader;
        }

        _shader = GD.Load<Shader>("res://shaders/materials/pbr_weight2.gdshader");
        if (_shader == null) {
            _shaderLoadFailed = true;
            CoreLog.Warn("road transition material: pbr_weight2.gdshader not found");
        }

        return _shader;
    }

    static Texture2D? CreateBaseTexture(MatFile mat) {
        if (mat.tobjs.Length == 0) {
            return null;
        }

        var tobj = mat.tobjs[0];
        return tobj.ImageData == null ? null : DdsTextureFactory.CreateTexture(tobj.ImageData, tobj.tobjPath);
    }

    static Color AverageDiffuse(float[]? a, float[]? b) {
        float ar = a is { Length: >= 3 } ? a[0] : 1f;
        float ag = a is { Length: >= 3 } ? a[1] : 1f;
        float ab = a is { Length: >= 3 } ? a[2] : 1f;
        float br = b is { Length: >= 3 } ? b[0] : 1f;
        float bg = b is { Length: >= 3 } ? b[1] : 1f;
        float bb = b is { Length: >= 3 } ? b[2] : 1f;
        return new Color((ar + br) * 0.5f, (ag + bg) * 0.5f, (ab + bb) * 0.5f, 1f);
    }
}
