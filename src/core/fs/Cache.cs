using BusDriver.Core;
using System;
using System.Collections.Generic;

namespace BusDriver.Core.fs {
public static class Cache {

    private static readonly Dictionary<string, PmdFile> _pmd = [];
    private static readonly Dictionary<string, TobjFile> _tobj = [];
    private static readonly Dictionary<string, MatFile> _mat = [];
    
    private static PddFile[] _pdd = [];

    public static TobjFile LoadTobj(string path) {
        _tobj.TryGetValue(path, out TobjFile? tobjFile);
        if (tobjFile == null) {
            tobjFile = new TobjFile(path);
            _tobj.Add(path, tobjFile);
        }
        return tobjFile;
    }

    public static MatFile LoadMat(string path) {
        _mat.TryGetValue(path, out MatFile? matFile);
        if (matFile == null) {
            matFile = new MatFile(path);
            _mat.Add(path, matFile);
        }
        return matFile;
    }

    public static PmdFile LoadPmd(string path) {
        _pmd.TryGetValue(path, out PmdFile? pmdFile);
        if (pmdFile == null) {
            pmdFile = new PmdFile(path);
            _pmd.Add(path, pmdFile);
        }
        return pmdFile;
    }
    
    public static void PreLoadPrefabDef() {
        DefReader prefabReader = new("/def/world/prefab.def");
        prefabReader.keys.TryGetValue("prefab_count", out string? temp);
        uint prefabCount = Convert.ToUInt32(temp);

        _pdd = new PddFile[prefabCount];
        for(uint i = 0; i < prefabCount; i++) {
            prefabReader.keys.TryGetValue("prefab" + i, out temp);
            if (temp == null) {
                throw new Exception($"prefab[{i}] is missing");
            }
            if (temp.Equals("\"\"")) {
                continue;
            }
            _pdd[i] = new PddFile(GamePaths.NormalizeRelativePath(temp[1..^1].Replace(".pmd", ".pdd")));
        }
    }

    public static int GetPddCount() {
        return _pdd.Length;
    }

    /// <summary>
    /// Prefab definition by index, or null when the index is outside the table or the slot is empty.
    /// <c>prefab.def</c> can leave holes (`prefabN=""`), so callers must null-check (the traffic graph
    /// baker used to dereference it unconditionally).
    /// </summary>
    public static PddFile? GetPdd(uint i) {
        return i < _pdd.Length ? _pdd[i] : null;
    }
}
}
