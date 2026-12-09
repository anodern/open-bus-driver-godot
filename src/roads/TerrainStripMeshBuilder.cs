using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using Godot;

namespace BusDriver;

public static class TerrainStripMeshBuilder
{
	public static int ResolveRowCount(MbdFile mbd, MbdFile.Road road, bool isLeft, MbdFile.RoadData sideData)
	{
		return RoadTerrainAdjacency.ResolveLinkedRowCount(mbd, road, isLeft, sideData);
	}

	public static int ResolveRowCount(MbdFile.RoadData sideData)
	{
		return TerrainRowLayout.ResolveRowCount(sideData.terrQuad);
	}

	public static int ResolvePrefabRowCount(MbdFile.PrefabTerrain terrain)
	{
		return terrain.terrQuad;
	}

	public static void AppendCrossSection(MeshAccumulator mesh, Vector3 edgePos, Vector3 right, bool lateralPositive, TerrainCrossSectionRow[] rows)
	{
		mesh.Add(edgePos);
		mesh.AddUv(new Vector2(edgePos.X * 0.5f, edgePos.Z * 0.5f));
		float num = (lateralPositive ? 1f : (-1f));
		for (int i = 0; i < rows.Length; i++)
		{
			TerrainCrossSectionRow terrainCrossSectionRow = rows[i];
			Vector3 vertex = edgePos + num * terrainCrossSectionRow.LateralDistance * right + terrainCrossSectionRow.HeightY * Vector3.Up;
			mesh.Add(vertex);
			mesh.AddUv(new Vector2(vertex.X * 0.5f, vertex.Z * 0.5f));
		}
	}

	public static void ConnectStripColumns(MeshAccumulator mesh, int rowCount, int columnIndex, int baseVertex)
	{
		if (rowCount <= 0 || columnIndex <= 0)
		{
			return;
		}
		int vertexCount = mesh.VertexCount;
		for (int i = 1; i <= rowCount; i++)
		{
			int num = baseVertex + i + columnIndex * (rowCount + 1);
			int a = num;
			int b = num - 1;
			int num2 = num - rowCount - 2;
			int num3 = num - rowCount - 1;
			if (IsValidQuad(vertexCount, a, b, num2, num3))
			{
				mesh.AddTriangle(a, b, num2);
				mesh.AddTriangle(a, num2, num3);
			}
		}
	}

	public static void ConnectStripColumnsMirrored(MeshAccumulator mesh, int rowCount, int columnIndex, int baseVertex)
	{
		if (rowCount <= 0 || columnIndex <= 0)
		{
			return;
		}
		int vertexCount = mesh.VertexCount;
		for (int i = 1; i <= rowCount; i++)
		{
			int num = baseVertex + i + columnIndex * (rowCount + 1);
			int a = num;
			int num2 = num - 1;
			int num3 = num - rowCount - 2;
			int num4 = num - rowCount - 1;
			if (IsValidQuad(vertexCount, a, num2, num3, num4))
			{
				mesh.AddTriangle(a, num3, num2);
				mesh.AddTriangle(a, num4, num3);
			}
		}
	}

	private static bool IsValidQuad(int vertexCount, int a, int b, int c, int d)
	{
		return a >= 0 && b >= 0 && c >= 0 && d >= 0 && a < vertexCount && b < vertexCount && c < vertexCount && d < vertexCount;
	}

	public static TerrainCrossSectionRow[] BuildCrossSection(MbdFile mbd, MbdFile.Road road, uint originIndex, bool isLeft, int columnIndex, int segmentColumns, int rowCount, TerrainProfile profile, float terrCoef, MbdFile.RoadData sideData, TerrainCrossSectionFrame noiseFrame)
	{
		RoadTerrainAdjacency.SideTerrain backwardSide = RoadTerrainAdjacency.GetBackwardSide(mbd, road, isLeft);
		RoadTerrainAdjacency.SideTerrain forwardSide = RoadTerrainAdjacency.GetForwardSide(mbd, road, isLeft);
		int transitionColumns = TerrainTransitionResolver.GetTransitionColumns(road.flag, isLeft);
		TerrainNoiseLevel terrainNoiseLevel = TerrainNoiseSampler.Resolve(road.flag, isLeft);
		if (columnIndex == 0)
		{
			TerrainNoiseLevel noise = (backwardSide.IsValid ? backwardSide.Noise : terrainNoiseLevel);
			return TerrainBoundarySampler.SampleBackwardAnchor(backwardSide, profile, terrCoef, rowCount, 0f, sideData.terrQuad, noise, noiseFrame);
		}
		if (forwardSide.IsPrefab)
		{
			int forwardStartColumn = TerrainTransitionResolver.GetForwardStartColumn(segmentColumns, transitionColumns);
			if (columnIndex >= forwardStartColumn)
			{
				float forwardHeightFactor = TerrainTransitionResolver.GetForwardHeightFactor(columnIndex, forwardStartColumn, segmentColumns);
				float forwardLateralFactor = TerrainTransitionResolver.GetForwardLateralFactor(columnIndex, forwardStartColumn, segmentColumns);
				return TerrainStripSampler.SampleCrossSection(profile, terrCoef, rowCount, 0f, terrainNoiseLevel, noiseFrame, forwardSide.Profile, forwardSide.Coef, forwardHeightFactor, forwardLateralFactor, 0f, forwardSide.RowCount, sideData.terrQuad);
			}
		}
		if (backwardSide.IsValid && columnIndex < transitionColumns)
		{
			float backwardHeightFactor = TerrainTransitionResolver.GetBackwardHeightFactor(columnIndex, transitionColumns);
			float backwardLateralFactor = TerrainTransitionResolver.GetBackwardLateralFactor(columnIndex, transitionColumns);
			return TerrainStripSampler.SampleCrossSection(profile, terrCoef, rowCount, 0f, terrainNoiseLevel, noiseFrame, backwardSide.Profile, backwardSide.Coef, backwardHeightFactor, backwardLateralFactor, 0f, backwardSide.RowCount, sideData.terrQuad);
		}
		return TerrainStripSampler.SampleCrossSection(profile, terrCoef, rowCount, 0f, terrainNoiseLevel, noiseFrame, null, 0f, 1f, 1f, 0f, -1, sideData.terrQuad);
	}
}
