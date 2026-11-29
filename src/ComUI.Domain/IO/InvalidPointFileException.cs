using System;

namespace ComUI.Domain.IO;

/// <summary>点云文本文件内容非法（行解析失败、无有效点等）。Domain 类型化异常（零日志依赖，边界层决定如何呈现）。</summary>
public sealed class InvalidPointFileException : Exception
{
    /// <summary>以错误描述构造。</summary>
    public InvalidPointFileException(string message) : base(message)
    {
    }

    /// <summary>以错误描述与内层异常构造。</summary>
    public InvalidPointFileException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
