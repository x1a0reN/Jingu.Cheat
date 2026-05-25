using System;
using System.Collections.Generic;

namespace JinguCheat.Overlay.Cheat.GameBridge
{
    /// <summary>
    /// <see cref="GameBridge.CheckSymbols"/> 用于把 <c>RequiredSymbols</c> 元素解析为
    /// 四种形式之一的纯文本解析器。详见 design.md §6.4。
    /// </summary>
    /// <remarks>
    /// 支持的语法：
    /// <list type="bullet">
    /// <item><description><c>Type</c>：仅检查类型存在（含命名空间形式 <c>Fight.GamePlay</c>）。</description></item>
    /// <item><description><c>Type.field</c>：检查类型 + 字段，按最后一个 <c>.</c> 拆分。</description></item>
    /// <item><description><c>Type.method(arity)</c>：括号体为纯数字时的"按 arity 匹配"。</description></item>
    /// <item><description><c>Type.method(T1,T2,...)</c>：括号体为类型名列表时的"按精确签名匹配"。</description></item>
    /// </list>
    /// 由于 <c>Type</c> 形式天然包含 <c>.</c>（命名空间），与 <c>Type.field</c> 在语法上无法区分，
    /// 解析时把"无括号"统一归为 <see cref="SymbolKind.TypeOrField"/>，由
    /// <see cref="GameBridge"/> 在校验阶段先按 Type 试、再回退按 Field 试。
    /// </remarks>
    internal enum SymbolKind
    {
        /// <summary>无括号：可能是单个 Type，也可能是 Type.field。校验阶段决定。</summary>
        TypeOrField,
        /// <summary>方法 + 形参个数：<c>Foo.Bar(2)</c>。</summary>
        MethodArity,
        /// <summary>方法 + 形参类型列表：<c>Foo.Bar(int,bool)</c>。</summary>
        MethodSignature,
        /// <summary>非法语法（缺右括号、空 head、空 method 名等）。</summary>
        Invalid,
    }

    /// <summary>
    /// 符号解析结果。值类型，无堆分配（<see cref="ParamTypes"/> 仅 MethodSignature 使用）。
    /// </summary>
    internal readonly struct ParsedSymbol
    {
        /// <summary>原始符号，原样保留供日志 / 错误消息使用。</summary>
        public readonly string Raw;
        /// <summary>语法分类。</summary>
        public readonly SymbolKind Kind;
        /// <summary>
        /// 类型全名候选：
        /// <list type="bullet">
        /// <item><description><see cref="SymbolKind.TypeOrField"/>：等于 <see cref="Raw"/>；</description></item>
        /// <item><description>方法两种形式：head（去掉括号部分）按 last <c>.</c> 拆出的左侧。</description></item>
        /// </list>
        /// </summary>
        public readonly string TypeName;
        /// <summary>
        /// 成员名候选：
        /// <list type="bullet">
        /// <item><description><see cref="SymbolKind.TypeOrField"/>：last <c>.</c> 右侧（无 dot 时为 null）；</description></item>
        /// <item><description>方法两种形式：方法名。</description></item>
        /// </list>
        /// </summary>
        public readonly string MemberName;
        /// <summary><see cref="SymbolKind.MethodArity"/> 时的形参个数。</summary>
        public readonly int Arity;
        /// <summary><see cref="SymbolKind.MethodSignature"/> 时的形参类型名（已 trim）。其他形式为 null。</summary>
        public readonly string[] ParamTypes;

        internal ParsedSymbol(string raw, SymbolKind kind, string typeName, string memberName, int arity, string[] paramTypes)
        {
            Raw = raw;
            Kind = kind;
            TypeName = typeName;
            MemberName = memberName;
            Arity = arity;
            ParamTypes = paramTypes;
        }

        internal static ParsedSymbol Invalid(string raw)
            => new ParsedSymbol(raw, SymbolKind.Invalid, null, null, 0, null);
    }

    /// <summary>
    /// 把符号字符串解析为 <see cref="ParsedSymbol"/> 的纯函数式工具。
    /// 不依赖任何运行时反射，便于单元测试。
    /// </summary>
    internal static class SymbolParser
    {
        /// <summary>
        /// 解析单个符号。失败时返回 <see cref="SymbolKind.Invalid"/>，由调用方决定如何处理（一般直接计为 missing）。
        /// </summary>
        /// <param name="symbol">原始符号，如 <c>SaveData.m_hp</c> / <c>SaveData.RecoverPercent(2)</c>。</param>
        public static ParsedSymbol Parse(string symbol)
        {
            if (string.IsNullOrEmpty(symbol)) return ParsedSymbol.Invalid(symbol);
            // 含尖括号的泛型语法（如 List<int>）暂不支持，整体当 Type 看，由 ResolveType 自行决定可用性
            int parenStart = symbol.IndexOf('(');
            if (parenStart < 0)
            {
                int lastDot = symbol.LastIndexOf('.');
                string memberName = lastDot > 0 && lastDot < symbol.Length - 1
                    ? symbol.Substring(lastDot + 1)
                    : null;
                // TypeOrField：把 last-dot 拆分结果一并塞进结构体，校验时优先按 Type 试，再回退到 Field
                return new ParsedSymbol(symbol, SymbolKind.TypeOrField, symbol, memberName, 0, null);
            }

            // 方法形式：必须以 ')' 结尾（允许末尾空白）
            if (symbol[symbol.Length - 1] != ')') return ParsedSymbol.Invalid(symbol);
            string head = symbol.Substring(0, parenStart);
            int bodyLen = symbol.Length - parenStart - 2;
            string body = bodyLen > 0 ? symbol.Substring(parenStart + 1, bodyLen) : string.Empty;

            int headLastDot = head.LastIndexOf('.');
            if (headLastDot <= 0 || headLastDot >= head.Length - 1) return ParsedSymbol.Invalid(symbol);
            string typeName = head.Substring(0, headLastDot);
            string methodName = head.Substring(headLastDot + 1);
            if (string.IsNullOrEmpty(typeName) || string.IsNullOrEmpty(methodName)) return ParsedSymbol.Invalid(symbol);

            string trimmedBody = body.Trim();
            if (trimmedBody.Length == 0)
            {
                // 空括号 = arity 0，也走 MethodArity
                return new ParsedSymbol(symbol, SymbolKind.MethodArity, typeName, methodName, 0, null);
            }

            if (IsAllDigits(trimmedBody))
            {
                if (!int.TryParse(trimmedBody, out int arity) || arity < 0) return ParsedSymbol.Invalid(symbol);
                return new ParsedSymbol(symbol, SymbolKind.MethodArity, typeName, methodName, arity, null);
            }

            // MethodSignature：按逗号拆，trim 后塞数组；任意空段视为非法
            string[] parts = trimmedBody.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                parts[i] = parts[i].Trim();
                if (parts[i].Length == 0) return ParsedSymbol.Invalid(symbol);
            }
            return new ParsedSymbol(symbol, SymbolKind.MethodSignature, typeName, methodName, parts.Length, parts);
        }

        private static bool IsAllDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c < '0' || c > '9') return false;
            }
            return true;
        }

        /// <summary>
        /// 把 C# 简称（<c>int</c> / <c>bool</c> / <c>string</c> 等）映射到对应 <see cref="Type"/>。
        /// 命中失败返回 null，让 <see cref="ReflectionCache.ResolveType"/> 接力解析全限定名。
        /// </summary>
        public static Type MapPrimitiveAlias(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            switch (name)
            {
                case "int": return typeof(int);
                case "uint": return typeof(uint);
                case "long": return typeof(long);
                case "ulong": return typeof(ulong);
                case "short": return typeof(short);
                case "ushort": return typeof(ushort);
                case "byte": return typeof(byte);
                case "sbyte": return typeof(sbyte);
                case "float": return typeof(float);
                case "double": return typeof(double);
                case "decimal": return typeof(decimal);
                case "bool": return typeof(bool);
                case "char": return typeof(char);
                case "string": return typeof(string);
                case "object": return typeof(object);
                case "void": return typeof(void);
                default: return null;
            }
        }
    }
}
