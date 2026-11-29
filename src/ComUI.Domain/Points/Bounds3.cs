using System;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

namespace ComUI.Domain.Points;

/// <summary>
/// 轴对齐包围盒（float 局部坐标系）。空盒约定（蓝图 §3.2/§3.6，空帧合法）：空帧盒为哨兵
/// Min=(+∞,+∞,+∞)、Max=(−∞,−∞,−∞)；<see cref="IsEmpty"/> 判空用严格 Min&gt;Max——
/// 单点盒与扁平盒（某轴 Min==Max）是合法的非空盒。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct Bounds3
{
    /// <summary>最小角点。</summary>
    public Vector3 Min;

    /// <summary>最大角点。</summary>
    public Vector3 Max;

    /// <summary>空盒：Min=(+∞,+∞,+∞)、Max=(−∞,−∞,−∞)。对空盒继续 Union 即得有效盒。</summary>
    public static Bounds3 Empty => new()
    {
        Min = new Vector3(float.PositiveInfinity),
        Max = new Vector3(float.NegativeInfinity),
    };

    /// <summary>是否为空盒（任一轴严格 Min &gt; Max，即哨兵 ±∞ 盒）。单点盒与扁平盒（某轴 Min==Max）合法非空。</summary>
    public readonly bool IsEmpty => Min.X > Max.X || Min.Y > Max.Y || Min.Z > Max.Z;

    /// <summary>并入一个点（扩展包围盒）。</summary>
    public void Union(Vector3 p)
    {
        if (p.X < Min.X) Min.X = p.X;
        if (p.Y < Min.Y) Min.Y = p.Y;
        if (p.Z < Min.Z) Min.Z = p.Z;
        if (p.X > Max.X) Max.X = p.X;
        if (p.Y > Max.Y) Max.Y = p.Y;
        if (p.Z > Max.Z) Max.Z = p.Z;
    }

    /// <summary>并入另一个包围盒。</summary>
    public void Union(in Bounds3 other)
    {
        if (other.IsEmpty) return;
        Union(other.Min);
        Union(other.Max);
    }

    /// <summary>点是否在盒内（含边界；空盒恒 false）。</summary>
    public readonly bool Contains(Vector3 p)
        => !IsEmpty
        && p.X >= Min.X && p.X <= Max.X
        && p.Y >= Min.Y && p.Y <= Max.Y
        && p.Z >= Min.Z && p.Z <= Max.Z;

    /// <summary>对角线向量（Max − Min；空盒无意义）。</summary>
    public readonly Vector3 Diagonal => Max - Min;

    /// <summary>中心点（空盒无意义）。</summary>
    public readonly Vector3 Center => (Min + Max) * 0.5f;
}
