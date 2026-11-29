using OpenTK.Mathematics;

namespace ComUI.Plugin.Cloud3D;

// （D3c：CloudSelection 全选/反选字节掩码纯函数随 Sel 字节掩码表示退役——选区单一表示=SelectionMask，
//   全选/反选=索引集构造经 ApplySelMask；本文件仅存 CloudCamera。）

/// <summary>相机步进纯函数（可测试）：与拖拽 orbit 同公式（pitch 绕当前 right 轴），锁定竖直轴时忽略 pitch。</summary>
public static class CloudCamera
{
    public static Quaternion NudgeOrientation(
        Quaternion current, double yawDeg, double pitchDeg, bool lockPitch = false)
    {
        var qYaw = Quaternion.FromAxisAngle(
            Vector3.UnitY, (float)(yawDeg * Math.PI / 180.0));
        if (lockPitch) return Quaternion.Normalize(qYaw * current);
        var right = Vector3.Transform(Vector3.UnitX, current);
        var qPitch = Quaternion.FromAxisAngle(
            right, (float)(pitchDeg * Math.PI / 180.0));
        return Quaternion.Normalize(qPitch * qYaw * current);
    }
}
