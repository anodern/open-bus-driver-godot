using BusDriver.Core;
using System;
using System.IO;
using System.Text;


// ReSharper disable MemberCanBePrivate.Global

namespace BusDriver.Core.fs {
public abstract class Origin {
    public OriginType nodeType;
    public NodeBoundData dataHead;
    public uint flag;
    public byte distance;
    public abstract void Read(BinaryReader br);
    public abstract void Write(BinaryWriter bw);
}

public class MbdNode {
    public Vec3 position;  // 位置
    public Vec3 direction; // 方向
    public uint backOrigin;  // 上一点原点号
    public uint thisOrigin;  // 下一点原点号(自身编号)
    public uint flag;        // 存储位信息
    public byte divF;        // F分割
    
    public MbdNode() : this(0x00) { }
    
    public MbdNode(uint index) {
        position = Vec3.Zero;
        direction = Vec3.Zero;
        backOrigin = 0xFFFFFFFF;
        thisOrigin = index;
        flag = 0x01;
        divF = 0xFF;
    }
    
    public MbdNode(BinaryReader br) {
        position = Util.ReadVector3(br);
        direction = Util.ReadVector3(br);
        backOrigin = br.ReadUInt32();
        thisOrigin = br.ReadUInt32();
        flag = br.ReadUInt32();
        divF = br.ReadByte();
    }
    
    public void Write(BinaryWriter bw) {
        Util.WriteVector3(bw, position);
        Util.WriteVector3(bw, direction);
        
        bw.Write(backOrigin);
        bw.Write(thisOrigin);
        bw.Write(flag);
        bw.Write(divF);
    }

}

public enum OriginType: uint {
    Building=0x01, Road=0x02, Prefab=0x03, Model=0x04, MissionPoint=0x05, CutPlane=0x07,
    Mover=0x08, NoWeather=0x0A, City=0x0B, QuestPoint=0x0D, BusStop=0x0E,
    AnimatedModel=0x0F, MissionModel=0x10
}

public class MbdFile {
    public const uint fileHead = 0xD4;

    /// <summary>地图文件尾部编辑器块长度（原版写方固定产物，位于节点数组之后、EOF 之前）。</summary>
    public const int EditorTailSize = 40;

    /// <summary>尾部编辑器块口令在块内的偏移。</summary>
    public const int EditorTailMarkerOffset = 12;

    /// <summary>尾部编辑器块口令字节。落盘是 leet 拼写（e→3,i→1,o→0,a→4），不是明文 "editorheader"。</summary>
    public const string EditorTailMarker = "3d1t0rh34d3r";

    public uint nodeCount;
    public uint originCount;
    public Origin[] origins;
    public MbdNode[] nodes;

    /// <summary>40 B 原始尾块；null = 旧版/无尾块文件（读取兼容，保存时不自行编造）。</summary>
    public byte[]? editorTail;

    /// <summary>打开来源（VFS 相对路径或物理路径），仅用于诊断。</summary>
    public string? sourcePath;

    /// <summary>是否含有 40 B 编辑器尾块。</summary>
    public bool HasEditorTail => editorTail is { Length: EditorTailSize };

    /// <summary>尾块口令字节是否为原版值（"3d1t0rh34d3r"）。</summary>
    public bool HasValidEditorTailMarker => HasEditorTail &&
        editorTail.AsSpan(EditorTailMarkerOffset, EditorTailMarker.Length)
            .SequenceEqual(Encoding.ASCII.GetBytes(EditorTailMarker));


    public MbdNode GetNode(uint i) => nodes[i];
    public Origin GetOrigin(uint i) => origins[i];
    public Origin GetThisOrigin(MbdNode MbdNode) => origins[MbdNode.thisOrigin];
    public Origin GetBackOrigin(MbdNode MbdNode) => origins[MbdNode.backOrigin];

    public MbdFile() {
        // 默认构造函数，用于创建新的MBD文件
        nodeCount = 0;
        originCount = 0;
        origins = [];
        nodes = [];
    }

    public MbdFile(string mapPath) {
        var normalized = GamePaths.NormalizeRelativePath(mapPath);
        sourcePath = normalized;
        using var br = FsIO.OpenBinaryReader(normalized);
        ReadFrom(br);
    }

    /// <summary>测试/工具用：从内存字节解析（不经过 VFS）。</summary>
    public static MbdFile FromBytes(byte[] data) {
        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
        var mbd = new MbdFile();
        mbd.ReadFrom(br);
        return mbd;
    }

    /// <summary>从流解析（调用方负责流的生命周期）。</summary>
    public MbdFile(Stream stream) {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        ReadFrom(br);
    }

    /// <summary>读文件头 + origin 区 + 节点区 + 40 B 编辑器尾块。</summary>
    public void ReadFrom(BinaryReader br) {
        long headerOffset = br.BaseStream.CanSeek ? br.BaseStream.Position : 0;
        uint magic = br.ReadUInt32();
        if (magic != fileHead) {
            throw new InvalidDataException(
                $"MBD 文件头魔数错误：期望 0x{fileHead:X}，实际 0x{magic:X}（偏移 0x{headerOffset:X}）");
        }
        nodeCount = br.ReadUInt32();
        originCount = br.ReadUInt32();

        // DefLib.Load();
        // prefab.def 是 Prefab 记录长度的来源；未挂载 base（如纯内存 fixture）时跳过，
        // 只有真正解析到 Prefab 才会因缺少 PDD 失败。
        if (GamePaths.Vfs.Exists("def/world/prefab.def")) {
            Cache.PreLoadPrefabDef();
        }
        origins = new Origin[originCount];
        nodes = new MbdNode[nodeCount];
        ReadFile(br);
        ReadEditorTail(br);
    }

    /// <summary>
    /// 读取节点区之后的 40 B 编辑器尾块：恰好 40 B 则原样保留；0 B 视为无尾块的旧文件；
    /// 其它长度视为损坏（抛 <see cref="InvalidDataException"/>，不做猜测）。
    /// </summary>
    public void ReadEditorTail(BinaryReader br) {
        long tailOffset = br.BaseStream.CanSeek ? br.BaseStream.Position : -1;
        byte[] rest;
        if (br.BaseStream.CanSeek) {
            long remain = br.BaseStream.Length - tailOffset;
            if (remain == 0) {
                editorTail = null;
                return;
            }
            if (remain < 0 || remain > EditorTailSize) {
                throw new InvalidDataException(
                    $"MBD 节点区之后剩余 {remain} B（期望 0 或 {EditorTailSize} B 尾块；偏移 0x{tailOffset:X}）");
            }
            rest = br.ReadBytes((int)remain);
        } else {
            using var ms = new MemoryStream();
            br.BaseStream.CopyTo(ms);
            rest = ms.ToArray();
        }
        if (rest.Length != EditorTailSize) {
            throw new InvalidDataException(
                $"MBD 编辑器尾块长度 {rest.Length} B（期望 {EditorTailSize} B；偏移 0x{tailOffset:X}）");
        }
        editorTail = rest;
    }

    public void ReadFile(BinaryReader br) {
        for(uint i = 0;i<originCount;i++) {
            uint nodeType = br.ReadUInt32();
            switch(nodeType) {
                case 0x02: origins[i] = new Road(br); break;
                case 0x03: origins[i] = new Prefab(br); break;
                case 0x01: origins[i] = new Building(br); break;
                case 0x04: origins[i] = new Model(br); break;
                case 0x05: origins[i] = new MissionPoint(br); break;
                case 0x07: origins[i] = new CutPlane(br); break;
                case 0x08: origins[i] = new Mover(br); break;
                case 0x0B: origins[i] = new City(br); break;
                case 0x0D: origins[i] = new QuestPoint(br); break;
                case 0x0A: origins[i] = new NoWeather(br); break;
                case 0x0E: origins[i] = new BusStop(br); break;
                case 0x0F: origins[i] = new AnimatedModel(br); break;
                case 0x10: origins[i] = new MissionModel(br); break;
                default: {
                    // 原版对未知类型直接报错；0x06/0x09/0x0C 都属于该情形。
                    // 这里必须**致命失败**：如果只记录错误并 continue，记录体不会被消费，
                    // 后续所有 origin 都会错位（静默数据损坏），比直接报错危险得多。
                    long recordOffset = br.BaseStream.CanSeek ? br.BaseStream.Position - 4 : -1;
                    CoreLog.Error($"原点:{i:D}|错误的原点类型:{nodeType}");
                    throw new InvalidDataException(
                        $"MBD origin[{i}] 的类型码 0x{nodeType:X} 未知（记录偏移 0x{recordOffset:X}）；继续解析会导致整表错位");
                }
            }
        }
        for (uint i = 0; i < nodeCount; i++) {
            nodes[i] = new MbdNode(br);
            
        }
    }

    public void WriteFile(BinaryWriter bw) {
        // Write origins
        for (uint i = 0; i < originCount; i++) {
            if (origins[i] != null) {
                bw.Write((uint)origins[i].nodeType);
                origins[i].Write(bw);
            }
        }
        
        // Write nodes
        for (uint i = 0; i < nodeCount; i++) {
            if (nodes[i] != null) {
                nodes[i].Write(bw);
            }
        }

        // 40 B 编辑器尾块（原样写回；无尾块的旧文件不凭空生成）
        if (editorTail != null) {
            if (editorTail.Length != EditorTailSize) {
                throw new InvalidDataException(
                    $"MBD 编辑器尾块长度 {editorTail.Length} B（期望 {EditorTailSize} B）");
            }
            bw.Write(editorTail);
        }
    }

    /// <summary>序列化为完整 MBD 字节（header + origins + nodes + tail），供原子写/往返测试使用。</summary>
    public byte[] ToBytes() {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true)) {
            bw.Write(fileHead);
            bw.Write(nodeCount);
            bw.Write(originCount);
            WriteFile(bw);
            bw.Flush();
        }
        return ms.ToArray();
    }

    /// <summary>保存前不变量断言：计数与数组一致、无 null 元素、尾块长度合法。</summary>
    public void ValidateForSave() {
        if (origins == null || origins.Length != originCount) {
            throw new InvalidOperationException(
                $"MBD 保存前置检查失败：origins 数组长度 {origins?.Length ?? 0} ≠ originCount {originCount}");
        }
        if (nodes == null || nodes.Length != nodeCount) {
            throw new InvalidOperationException(
                $"MBD 保存前置检查失败：nodes 数组长度 {nodes?.Length ?? 0} ≠ nodeCount {nodeCount}");
        }
        for (int i = 0; i < origins.Length; i++) {
            if (origins[i] == null) {
                throw new InvalidOperationException($"MBD 保存前置检查失败：origin[{i}] 为 null（写出会错位）");
            }
        }
        for (int i = 0; i < nodes.Length; i++) {
            if (nodes[i] == null) {
                throw new InvalidOperationException($"MBD 保存前置检查失败：node[{i}] 为 null（写出会错位）");
            }
        }
        if (editorTail != null && editorTail.Length != EditorTailSize) {
            throw new InvalidOperationException(
                $"MBD 保存前置检查失败：尾块长度 {editorTail.Length} B（期望 {EditorTailSize} B）");
        }
        if (editorTail != null && !HasValidEditorTailMarker) {
            CoreLog.Warn("MBD 尾块口令不是原版值 \"3d1t0rh34d3r\"：仍按 raw 原样写回，请确认来源");
        }
    }

    /// <summary>保存到宿主路径（VFS 只读；编辑器工具链使用 <c>MapFileWriter</c> 做原子写/备份）。</summary>
    public void SaveToFile(string mapPath) {
        ValidateForSave();
        byte[] bytes = ToBytes();
        File.WriteAllBytes(mapPath, bytes);
        CoreLog.Info($"MBD文件已保存到: {mapPath}（{bytes.Length} B，尾块 {(editorTail != null ? "有" : "无")})");
    }

    public sealed class Road: Origin {
        public uint roadNum;
        public uint matNum;
        public uint startIndex;
        public uint endIndex;
        public RoadData dataLeft;
        public RoadData dataRight;
        public ushort centerNum;
        public float tangent;
        public uint unknown;
        public uint signCount;
        public SignData[] signs;
        public uint brushCount;
        public BrushData[] brushs;
        public Road() : this(0x00) { }
        public Road(uint index) {
            nodeType = (OriginType)0x02;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            roadNum = 0x00;
            matNum = 0x00;
            startIndex = index;
            endIndex = index + 1;
            dataRight = new RoadData();
            dataLeft = new RoadData();
            centerNum = 0x00;
            tangent = 10.0f;
            unknown = 0x000186A0;
            signCount = 0x00;
            signs = [];
            brushCount = 0x00;
            brushs = [];
        }
        
        public Road(BinaryReader br) {
            nodeType = (OriginType)0x02;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            roadNum = br.ReadUInt32();
            matNum = br.ReadUInt32();
            startIndex = br.ReadUInt32();
            endIndex = br.ReadUInt32();
            dataRight = new RoadData(br);
            dataLeft = new RoadData(br);
            centerNum = br.ReadUInt16();
            tangent = br.ReadSingle();
            unknown = br.ReadUInt32();
            signCount = br.ReadUInt32();
            if (signCount > 0) {
                signs = new SignData[signCount];
                for(int i = 0; i < signCount; i++) {
                    signs[i] = new SignData(br);
                }
            }
            brushCount = br.ReadUInt32();
            
            if (brushCount > 0) {
                brushs = new BrushData[brushCount];
                for(int i = 0; i < brushCount; i++) {
                    brushs[i] = new BrushData(br);
                }
            }
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(roadNum);
            bw.Write(matNum);
            bw.Write(startIndex);
            bw.Write(endIndex);
            dataRight.Write(bw);
            dataLeft.Write(bw);
            bw.Write(centerNum);
            bw.Write(tangent);
            bw.Write(unknown);
            bw.Write(signCount);
            if (signCount > 0 && signs != null) {
                for(int i = 0; i < signCount; i++) {
                    signs[i].Write(bw);
                }
            }
            bw.Write(brushCount);
            if (brushCount > 0 && brushs != null) {
                for(int i = 0; i < brushCount; i++) {
                    brushs[i].Write(bw);
                }
            }
        }
        
        public override string ToString() {
            return $"Road(编号:{roadNum:g},材质:{matNum:g}";
        }
        
        public float SidewalkWidthL {
            get {
                float width = 8f;
                bool left12 = GameFlags.GetFlag(flag, (uint)Flag.LeftSidewalk12);
                bool left02 = GameFlags.GetFlag(flag, (uint)Flag.LeftSidewalk02);
                if(left02 && left12) width = 0f;
                else if(left12) width = 12f;
                else if(left02) width = 2f;
                return width;
            }
        }
        
        public float SidewalkWidthR {
            get {
                float width = 8f;
                bool left12 = GameFlags.GetFlag(flag, (uint)Flag.RightSidewalk12);
                bool left02 = GameFlags.GetFlag(flag, (uint)Flag.RightSidewalk02);
                if(left02 && left12) width = 0f;
                else if(left12) width = 12f;
                else if(left02) width = 2f;
                return width;
            }
        }

        public enum Flag: uint {
            LeftNoise50 = 0x01,
            LeftNoise00 = 0x02,
            RightNoise50 = 0x04,
            RightNoise00 = 0x08,
            LeftTrans8 = 0x10,
            LeftTrans4 = 0x20,
            RightTrans8 = 0x40,
            RightTrans4 = 0x80,

            LeftSidewalk12 = 0x0100,
            LeftSidewalk02 = 0x0200,
            RightSidewalk12 = 0x0400,
            RightSidewalk02 = 0x0800,
            NoRandomSign = 0x2000,   //无随机物体?
            Cracks = 0x4000,

            Terrain = 0x010000,  //TODO: 道路模型 or 模型 ? railing/model
            // 原版 RT_DIALOG 100 的控件位（recon/map-editor-notes/property-dialogs-2026-11-04.md）：
            // Invert railing 左/右 = 0x40000/0x20000；Shift models 左/右 = 0x200000/0x100000。
            LeftInvertRailing = 0x040000,
            RightInvertRailing = 0x020000,
            LeftShiftModels = 0x200000,
            RightShiftModels = 0x100000,
            CityRoad = 0x080000,
            NoTraffic = 0x400000,

            HalfRoadStep = 0x01000000,
            // 原版复选框是反相语义：勾选 = 清位（item+0x38 bit25）。
            ShowInUiMap = 0x02000000,
            NoSpeedSigns = 0x04000000, //无随机标志?
            NoBoundary = 0x08000000
        }
    }

    public class RoadData {
        public ushort railNum;
        public short railOffset;
        public ushort modelNum;
        public short modelOffset;
        public ushort modelDistance;
        public ushort terrMatNum;
        public ushort terrQuad;
        public ushort terrType;
        public float terrCoef;
        public ushort tree;
        public ushort sidewalk;
        public uint height;
        
        public RoadData() {
            railNum = 0xFFFF;
            railOffset = 0x00;
            modelNum = 0xFFFF;
            modelOffset = 0x00;
            modelDistance = 0x28;
            terrMatNum = 0x00;
            terrQuad = 0x08;
            terrType = 0x00;
            terrCoef = 1.0f;
            tree = 0xFFFF;
            sidewalk = 0xFFFF;
            height = 0x00;
        }
        
        public RoadData(BinaryReader br) {
            railNum = br.ReadUInt16();
            railOffset = br.ReadInt16();
            modelNum = br.ReadUInt16();
            modelOffset = br.ReadInt16();
            modelDistance = br.ReadUInt16();
            terrMatNum = br.ReadUInt16();
            terrQuad = br.ReadUInt16();
            terrType = br.ReadUInt16();
            terrCoef = br.ReadSingle();
            tree = br.ReadUInt16();
            sidewalk = br.ReadUInt16();
            height = br.ReadUInt32();
        }
        
        public void Write(BinaryWriter bw) {
            bw.Write(railNum);
            bw.Write(railOffset);
            bw.Write(modelNum);
            bw.Write(modelOffset);
            bw.Write(modelDistance);
            bw.Write(terrMatNum);
            bw.Write(terrQuad);
            bw.Write(terrType);
            bw.Write(terrCoef);
            bw.Write(tree);
            bw.Write(sidewalk);
            bw.Write(height);
        }
    }
    
    public class SignData {
        public uint signNum;
        public float offset;
        public uint flag;
        public float posCoef;
        public float height;
        public float rotation;
        public SignSubData data1;
        public SignSubData data2;
        public SignSubData data3;
        public SignData() {
            signNum = 0x00;
            offset = 0.0f;
            flag = 0x00;
            posCoef = 0.5f;
            height = 0.0f;
            rotation = 0.0f;
            data1 = new SignSubData();
            data2 = new SignSubData();
            data3 = new SignSubData();
        }
        
        public SignData(BinaryReader br) {
            signNum = br.ReadUInt32();
            offset = br.ReadSingle();
            flag = br.ReadUInt32();
            posCoef = br.ReadSingle();
            height = br.ReadSingle();
            rotation = br.ReadSingle();
            data1 = new SignSubData(br);
            data2 = new SignSubData(br);
            data3 = new SignSubData(br);
        }
        
        public void Write(BinaryWriter bw) {
            bw.Write(signNum);
            bw.Write(offset);
            bw.Write(flag);
            bw.Write(posCoef);
            bw.Write(height);
            bw.Write(rotation);
            data1.Write(bw);
            data2.Write(bw);
            data3.Write(bw);
        }

        public class SignSubData {
            public ulong road;
            public Token text1;
            public Token text2;
            public SignSubData() {
                road = 0x00;
                text1 = new Token(0x00);
                text2 = new Token(0x00);
            }
            
            public SignSubData(BinaryReader br) {
                road = br.ReadUInt64();
                text1 = new Token(br.ReadUInt64());
                text2 = new Token(br.ReadUInt64());
            }
            
            public void Write(BinaryWriter bw) {
                bw.Write(road);
                bw.Write(text1.Value);
                bw.Write(text2.Value);
            }
        }

        public enum Flag {
            _1Left = 0x01,
            _1Right = 0x02,
            _2Left = 0x04,
            _2Right = 0x08,
            _3Left = 0x10,
            _3Right = 0x20,

            _1N = 0x0100,
            _1E = 0x0200,
            _1W = 0x0400,
            _2N = 0x1000,
            _2E = 0x2000,
            _2W = 0x4000,

            _3N = 0x010000,
            _3E = 0x020000,
            _3W = 0x040000,

            FollowRoad = 0x01000000
        }
    }
    
    public class BrushData {
        public uint matNum;
        public uint stampNum;
        public int tIndex;
        public int nIndex;
        public BrushData(uint matNum, uint stampNum, int tIndex, int nIndex) {
            this.matNum = matNum;
            this.stampNum = stampNum;
            this.tIndex = tIndex;
            this.nIndex = nIndex;
        }
        public BrushData(BinaryReader br) {
            matNum = br.ReadUInt32();
            stampNum = br.ReadUInt32();
            tIndex = br.ReadInt32();
            nIndex = br.ReadInt32();
        }
        
        public void Write(BinaryWriter bw) {
            bw.Write(matNum);
            bw.Write(stampNum);
            bw.Write(tIndex);
            bw.Write(nIndex);
        }
    }

    public sealed class Prefab: Origin {
        public uint prefabNum;     //路口表中编号
        public uint lookNum;       //look编号
        //public uint redIndex;      //原点编号
        public uint[] indexs;     //点编号数组
        public short unknown;      //0分隔符
        public short nodeIndex;   //pdd内原点号
        public short rotY;        //Y旋转
        public short rotZ;        //Z旋转
        public PrefabTerrain[] terrain;//地形数组
        public Prefab() : this(0x00) { }
        
        public Prefab(uint index) {
            nodeType = (OriginType)0x03;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            prefabNum = 0x00;
            lookNum = 0x00;

            indexs = new[] {index, index + 1, index + 2, index + 3};

            unknown=0x00;
            nodeIndex=0x00;
            rotY=0x00;
            rotZ=0x00;
            terrain = new PrefabTerrain[4];
            for (uint i = 0; i < terrain.Length; i++) {
                terrain[i] = new PrefabTerrain();
            }
        }
        
        public Prefab(BinaryReader br) {
            nodeType = (OriginType)0x03;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            prefabNum = br.ReadUInt32();
            lookNum = br.ReadUInt32();

            PddFile? pdd = Cache.GetPdd(prefabNum);
            if (pdd == null) {
                // An empty prefab.def slot has no node count, so the variable-length placement record cannot
                // be decoded; failing loudly beats silently desynchronising the rest of the map.
                throw new InvalidDataException($"MBD prefab placement references empty prefab def #{prefabNum}");
            }
            int prefabNodeCount = pdd.nodeCount;
            indexs = new uint[prefabNodeCount];
            for (uint i = 0; i < prefabNodeCount; i++) {
                indexs[i] = br.ReadUInt32();
            }

            unknown = br.ReadInt16();
            nodeIndex = br.ReadInt16();
            rotY = (short)-br.ReadInt16();
            rotZ = br.ReadInt16();
            terrain = new PrefabTerrain[prefabNodeCount];
            for (uint i = 0; i<prefabNodeCount; i++) {
                terrain[i] = new PrefabTerrain(br);
            }
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(prefabNum);
            bw.Write(lookNum);
            
            for (uint i = 0; i < indexs.Length; i++) {
                bw.Write(indexs[i]);
            }
            
            bw.Write(unknown);
            bw.Write(nodeIndex);
            bw.Write((short)-rotY);
            bw.Write(rotZ);
            
            for (uint i = 0; i < terrain.Length; i++) {
                terrain[i].Write(bw);
            }
        }
        
        public override string ToString() {
            return $"Prefab(编号:{prefabNum:D},外观:{lookNum:D})";
        }
    }
    
    public class PrefabTerrain {
        public byte terrQuad;      // 横向四边形层数（编辑器 Quad Count）
        public ushort terrMatNum;  // terrain.def 材质索引（Terrain shader），原版按 u16 读取
        public ushort terrType;    // terrain.def 剖面索引（Terrain profile）
        public float terCoef;      // 剖面高度系数（Profile coef.）
        public ushort tree;        // 植被
        public ushort reserved;    // 保留字段（原版写 0；读存写回以保证 Import 保真）

        public PrefabTerrain() {
            terrQuad = 0x00;
            terrMatNum = 0x00;
            terrType = 0x00;
            terCoef = 1.0f;
            tree = 0xFFFF;
            reserved = 0x00;
        }

        public PrefabTerrain(BinaryReader br) {
            terrQuad = br.ReadByte();
            terrType = br.ReadByte();
            reserved = br.ReadUInt16();
            terrMatNum = br.ReadUInt16();
            terCoef = br.ReadSingle();
            tree = br.ReadUInt16();
        }

        public void Write(BinaryWriter bw) {
            bw.Write(terrQuad);
            bw.Write((byte)terrType);
            bw.Write(reserved);
            bw.Write(terrMatNum);
            bw.Write(terCoef);
            bw.Write(tree);
        }
    }

    public sealed class Building: Origin {
        public uint buildingNum;
        public uint index0;
        public uint index1;
        public uint index2;
        public uint index3;
        public float length;
        public uint firstBuilding;
        public uint fbLook;
        public uint seed;
        /// <summary>
        /// Stretch ratio persisted by the editor: edge length / sum of the piece natural lengths.
        /// Kept for byte-exact round-trip; the spawner derives its own ratio from the built span.
        /// </summary>
        public float float1;
        public uint modelCount;
        public ModelData[] models;
        public uint addCount;
        public AddData[] adds;
        
        public Building(uint index) {
            nodeType = (OriginType)0x01;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            buildingNum = 0x00;
            index0 = index;
            index1 = index + 1;
            index2 = index + 2;
            index3 = index + 3;
            length = 10.0f;
            firstBuilding = 0xFFFFFFFF;
            fbLook = 0xFFFFFFFF;
            seed = 0x02;
            float1 = 0.0f;
            modelCount = 0x00;
            models = [];
            addCount = 0x00;
            adds = [];
        }
        
        public Building(BinaryReader br) {
            nodeType = (OriginType)0x01;
            Read(br);
        }
        
        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            buildingNum = br.ReadUInt32();
            index0 = br.ReadUInt32();
            index1 = br.ReadUInt32();
            index2 = br.ReadUInt32();
            index3 = br.ReadUInt32();
            length = br.ReadSingle();
            firstBuilding = br.ReadUInt32();
            fbLook = br.ReadUInt32();
            seed = br.ReadUInt32();
            float1 = br.ReadSingle();
            modelCount = br.ReadUInt32();
            models = new ModelData[modelCount];
            for(uint i = 0; i < modelCount; i++) {
                models[i].modelNum = br.ReadByte();
                models[i].baseLook = br.ReadByte();
                models[i].topLook = br.ReadByte();
                models[i].accLook = br.ReadByte();
            }

            addCount = br.ReadUInt32();
            adds = new AddData[addCount];
            for(uint i = 0;i<addCount;i++) {
                adds[i].baseModel = br.ReadByte();
                adds[i].topModel = br.ReadByte();
                adds[i].accModel = br.ReadByte();
                adds[i].unbyte = br.ReadByte();
            }
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(buildingNum);
            bw.Write(index0);
            bw.Write(index1);
            bw.Write(index2);
            bw.Write(index3);
            bw.Write(length);
            bw.Write(firstBuilding);
            bw.Write(fbLook);
            bw.Write(seed);
            bw.Write(float1);
            bw.Write(modelCount);
            if (models != null) {
                for(uint i = 0; i < modelCount; i++) {
                    bw.Write(models[i].modelNum);
                    bw.Write(models[i].baseLook);
                    bw.Write(models[i].topLook);
                    bw.Write(models[i].accLook);
                }
            }
            bw.Write(addCount);
            if (adds != null) {
                for(uint i = 0; i < addCount; i++) {
                    bw.Write(adds[i].baseModel);
                    bw.Write(adds[i].topModel);
                    bw.Write(adds[i].accModel);
                    bw.Write(adds[i].unbyte);
                }
            }
        }
        
        public override string ToString() {
            return $"Building(编号:{buildingNum:D},长度:{length:D})";
        }

        public struct ModelData {
            public byte modelNum;
            public byte baseLook;
            public byte topLook;
            public byte accLook;
        }
        
        public struct AddData {
            public byte baseModel;
            public byte topModel;
            public byte accModel;
            public byte unbyte;
        }
    }
    
    public sealed class Model:Origin {
        public uint modelNum;     //模型表中编号
        public uint matNum;       //模型变体
        public uint nodeIndex;    //原点号
        public Vec3 rotation;  //旋转
        public Vec3 scale;     //缩放
        public Model() : this(0x00) { }
        
        public Model(uint index) {
            nodeType = (OriginType)0x04;
            dataHead = new NodeBoundData();
            flag=0x00;
            distance=0x00;
            modelNum =0x00;
            matNum=0x00;
            nodeIndex=index;
            rotation = Vec3.Zero;
            scale = Vec3.One;
        }
        
        public Model(BinaryReader br) {
            nodeType = (OriginType)0x04;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            modelNum = br.ReadUInt32();
            matNum = br.ReadUInt32();
            nodeIndex = br.ReadUInt32();
            rotation = Util.ReadVector3(br);
            scale = Util.ReadVector3(br);
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(modelNum);
            bw.Write(matNum);
            bw.Write(nodeIndex);
            Util.WriteVector3(bw, rotation);
            Util.WriteVector3(bw, scale);
        }
        public override string ToString() {
            return $"Model(编号:{modelNum:D},外观:{matNum:D})";
        }
    }

    public sealed class CutPlane: Origin {
        public uint index1;  //起点编号
        public uint index2;  //终点编号
        public CutPlane(uint index) {
            nodeType = (OriginType)0x07;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            index1 = index;
            index2 = index+1;
        }
        public CutPlane(BinaryReader br) {
            nodeType = (OriginType)0x07;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            index1 = br.ReadUInt32();
            index2 = br.ReadUInt32();
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(index1);
            bw.Write(index2);
        }
        public override string ToString() {
            return $"CutPlane(起点:{index1:D},终点:{index2:D})";
        }
    }

    public sealed class Mover:Origin {
        public ushort moverNum;   //mover表中编号
        public float speed;       //速度
        public float delay;       //delay at end,延迟时间
        public uint tangentCount; //控制线数量
        public float[] tangents;  //控制线长度
        public uint nodeCount;    //节点数量
        public uint[] nodeIndexs; //节点编号

        /*bits
        白天移动 06 0000 0010
        白天移动 04 0000 0100
        往返移动 08 0000 1000
        直线移动 10 0001 0000
        曲线移动 01 0000 0001
        */
        public enum Flag : byte {
            UseCurve = 0x01,
            ActiveDay = 0x02,
            ActiveNight = 0x04,
            BounceAtEnd = 0x08,
            FollowDir = 0x10
        }

        public Mover() : this(0x00) { }
        public Mover(uint index) {
            nodeType = (OriginType)0x08;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            moverNum = 0x00;
            speed = 1.0f;
            delay = 0.0f;
            tangentCount = 0x01;
            tangents = new float[tangentCount];
            for (uint i = 0; i < tangentCount; i++) {
                tangents[i] = 2.0f;
            }
            nodeCount = 0x02;
            nodeIndexs = new uint[nodeCount];
            for(uint i = 0; i < nodeCount; i++) {
                nodeIndexs[i] = index + i;
            }
        }
        public Mover(BinaryReader br) {
            nodeType = (OriginType)0x08;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            moverNum = br.ReadUInt16();
            speed = br.ReadSingle();
            delay = br.ReadSingle();
            tangentCount = br.ReadUInt32();
            tangents = new float[tangentCount];
            for (uint i = 0; i<tangentCount; i++) {
                tangents[i] = br.ReadSingle();
            }
            nodeCount = br.ReadUInt32();
            nodeIndexs = new uint[nodeCount];
            for (uint i = 0; i < nodeCount; i++) {
                nodeIndexs[i] = br.ReadUInt32();
            }
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(moverNum);
            bw.Write(speed);
            bw.Write(delay);
            bw.Write(tangentCount);
            if (tangents != null) {
                for (uint i = 0; i < tangentCount; i++) {
                    bw.Write(tangents[i]);
                }
            }
            bw.Write(nodeCount);
            if (nodeIndexs != null) {
                for (uint i = 0; i < nodeCount; i++) {
                    bw.Write(nodeIndexs[i]);
                }
            }
        }
        public override string ToString() {
            return $"Mover(编号:{moverNum:D},节点数量:{nodeCount:D})";
        }
    }

    public sealed class City: Origin {
        public Token cityName; //城市名,long存储字符串
        public float width;    //宽度
        public float height;   //高度
        public uint nodeIndex; //原点号
        public City() : this(0x00) { }
        public City(uint index) {
            nodeType = (OriginType)0x0B;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            cityName = new Token(0x00);
            width = 100.0f;
            height = 100.0f;
            nodeIndex = index;
        }
        public City(BinaryReader br) {
            nodeType = (OriginType)0x0B;
            Read(br);
        }
        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            cityName = new Token(br.ReadUInt64());
            width = br.ReadSingle();
            height = br.ReadSingle();
            nodeIndex = br.ReadUInt32();
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(cityName.Value);
            bw.Write(width);
            bw.Write(height);
            bw.Write(nodeIndex);
        }
        public override string ToString() {
            return $"City(城市名:{cityName},宽度:{width:F},高度:{height:F})";
        }
    }

    public sealed class QuestPoint: Origin {
        public ulong missionName;  // 线路名,long存储字符串
        public uint nodeCount;     // 节点数
        public uint[] nodeIndexs;  // 节点编号数组
        public QuestPoint() : this(0x00) { }
        public QuestPoint(uint index) {
            nodeType = (OriginType)0x0D;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            missionName = 0x00;
            nodeCount = 0x02;
            nodeIndexs = new uint[nodeCount];
            for(uint i = 0;i<nodeCount;i++) {
                nodeIndexs[i]=index+i;
            }
        }
        public QuestPoint(BinaryReader br) {
            nodeType = (OriginType)0x0D;
            Read(br);
        }
        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            missionName  = br.ReadUInt64();
            nodeCount = br.ReadUInt32();
            nodeIndexs = new uint[nodeCount];
            for(int i = 0; i<nodeCount; i++) {
                nodeIndexs[i] = br.ReadUInt32();
            }
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(missionName);
            bw.Write(nodeCount);
            if (nodeIndexs != null) {
                for(int i = 0; i < nodeCount; i++) {
                    bw.Write(nodeIndexs[i]);
                }
            }
        }
        public override string ToString() {
            return $"QuestPoint(线路名:{Token.GetString(missionName)},节点数量:{nodeCount:D})";
        }
    }

    public sealed class NoWeather: Origin {
        public float width;     // 宽度
        public float height;    // 高度
        public uint nodeIndex;  // 原点号
        public NoWeather() : this(0x0) { }
        public NoWeather(uint index) {
            nodeType = (OriginType)0x0A;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            width = 100.0f;
            height = 100.0f;
            nodeIndex = index;
        }
        public NoWeather(BinaryReader br) {
            nodeType = (OriginType)0x0A;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            width  = br.ReadSingle();
            height = br.ReadSingle();
            nodeIndex = br.ReadUInt32();
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(width);
            bw.Write(height);
            bw.Write(nodeIndex);
        }
        
        public override string ToString() {
            return $"NoWeather(宽度:{width:F},高度:{height:F})";
        }
    }

    public sealed class BusStop: Origin {
        public ushort stopNum; //车站表中号
        public uint stopID;    //站点号
        public uint nodeIndex; //原点编号
        public BusStop() : this(0x00) { }
        public BusStop(uint index) {
            nodeType = (OriginType)0x0E;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            stopNum = 0x00;
            stopID = 0x00;
            nodeIndex=index;
        }
        public BusStop(BinaryReader br) {
            nodeType = (OriginType)0x0E;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            stopNum = br.ReadUInt16();
            stopID = br.ReadUInt32();
            nodeIndex = br.ReadUInt32();
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(stopNum);
            bw.Write(stopID);
            bw.Write(nodeIndex);
        }
        public override string ToString() {
            return $"BusStop(编号:{stopNum:D},站点编号:{stopID:D})";
        }
    }

    public sealed class AnimatedModel: Origin {
        public uint modelNum;
        public uint matNum;
        public uint nodeIndex;
        public Vec3 rotation;
        public Vec3 scale;

        public AnimatedModel() : this(0x00) { }

        public AnimatedModel(uint index) {
            nodeType = OriginType.AnimatedModel;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            modelNum = 0x00;
            matNum = 0x00;
            nodeIndex = index;
            rotation = Vec3.Zero;
            scale = Vec3.One;
        }

        public AnimatedModel(BinaryReader br) {
            nodeType = OriginType.AnimatedModel;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            modelNum = br.ReadUInt32();
            matNum = br.ReadUInt32();
            nodeIndex = br.ReadUInt32();
            rotation = Util.ReadVector3(br);
            scale = Util.ReadVector3(br);
        }

        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(modelNum);
            bw.Write(matNum);
            bw.Write(nodeIndex);
            Util.WriteVector3(bw, rotation);
            Util.WriteVector3(bw, scale);
        }
    }
    
    /// <summary>
    /// 0x05 = mission_point_item（"Generic Mission Point"）。此前本枚举缺失该类型，
    /// 一旦地图出现 0x05，<c>ReadFile</c> 的 default 分支不消费记录体 → 整表错位。
    /// 记录体 65 字节 = dataHead(40) + flag(4) + distance(1) + 未知 8 + nodeIndexs[3](12)。
    /// 原版对 distance 有 ≤3 的钳制。
    /// 10 张 base 地图实测均无该类型（有界否定），故解析路径尚缺真实样本验证。
    /// </summary>
    public sealed class MissionPoint: Origin {
        public uint unknownA;      // 未知字段（语义未确认）
        public uint unknownB;      // 未知字段（语义未确认）
        public const uint NodeCount = 3;
        public uint[] nodeIndexs;  // 节点编号（固定 3 个）

        public MissionPoint() : this(0x00) { }

        public MissionPoint(uint index) {
            nodeType = OriginType.MissionPoint;
            dataHead = new NodeBoundData();
            flag = 0x00;
            distance = 0x00;
            unknownA = 0x00;
            unknownB = 0x00;
            nodeIndexs = new uint[NodeCount];
            for (uint i = 0; i < NodeCount; i++) {
                nodeIndexs[i] = index + i;
            }
        }

        public MissionPoint(BinaryReader br) {
            nodeType = OriginType.MissionPoint;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            unknownA = br.ReadUInt32();
            unknownB = br.ReadUInt32();
            nodeIndexs = new uint[NodeCount];
            for (uint i = 0; i < NodeCount; i++) {
                nodeIndexs[i] = br.ReadUInt32();
            }
        }

        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(unknownA);
            bw.Write(unknownB);
            for (uint i = 0; i < NodeCount; i++) {
                bw.Write(nodeIndexs[i]);
            }
        }
    }

    public sealed class MissionModel: Origin {
        public uint modelNum;       //模型表中编号
        public uint matNum;         //模型变体号
        public uint nodeIndex;      //原点编号
        public Vec3 rotation;    //旋转
        public Vec3 scale;       //缩放
        public uint missionCount;   //线路数量
        public ulong[] missionName; //线路名,long存储字符串
        public MissionModel() : this(0x00) { }
        public MissionModel(uint index) {
            nodeType = (OriginType)0x10;
            dataHead = new NodeBoundData();
            flag=0x00;
            distance=0x00;
            modelNum =0x00;
            matNum=0x00;
            nodeIndex=index;
            rotation = Vec3.Zero;
            scale = Vec3.One;
            missionCount=0x00;
            missionName = [];
        }
        public MissionModel(BinaryReader br) {
            nodeType = (OriginType)0x10;
            Read(br);
        }

        public override void Read(BinaryReader br) {
            dataHead = new NodeBoundData(br);
            flag = br.ReadUInt32();
            distance = br.ReadByte();
            modelNum = br.ReadUInt32();
            matNum = br.ReadUInt32();
            nodeIndex = br.ReadUInt32();
            rotation = Util.ReadVector3(br);
            scale = Util.ReadVector3(br);
            missionCount = br.ReadUInt32();
            missionName = new ulong[missionCount];
            for(int i = 0;i<missionCount;i++) {
                missionName[i] = br.ReadUInt64();
            }
        }
        
        public override void Write(BinaryWriter bw) {
            dataHead.Write(bw);
            bw.Write(flag);
            bw.Write(distance);
            bw.Write(modelNum);
            bw.Write(matNum);
            bw.Write(nodeIndex);
            Util.WriteVector3(bw, rotation);
            Util.WriteVector3(bw, scale);
            bw.Write(missionCount);
            if (missionName != null) {
                for(int i = 0; i < missionCount; i++) {
                    bw.Write(missionName[i]);
                }
            }
        }
        public override string ToString() {
            return $"MissionModel(编号:{modelNum:g},外观:{matNum:g},线路数量:{missionCount:g}";
        }
    }

    // 旧的 MapData（36 B：3f + 3×u32 + 3f）已删除：它是死代码，且与真实 40 B 尾块布局不同
    // （少 1 个 f32），不能接线；真实尾块走 MbdFile.editorTail + BusDriver.Core.Editor.MbdTailBlock。
}
}
