using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using JinguCheat.Overlay.Core;
using UnityEngine;

namespace JinguCheat.Overlay.Bootstrap
{
    /// <summary>
    /// 极简配置文件读写器，替代 BepInEx 的 ConfigFile / ConfigEntry。
    /// <para>
    /// 文件格式：UTF-8 无 BOM，<c>key=value</c> 行，<c>#</c> 起注释。
    /// 选这个格式而不是 JSON 是因为：
    /// <list type="bullet">
    ///   <item>.NET 4.7.2 无内置 JSON 解析器</item>
    ///   <item>Unity China 精简 mscorlib 中部分 JSON 依赖的反射/IO API 缺失</item>
    ///   <item>当前我们只有少量配置项，INI 足以覆盖</item>
    /// </list>
    /// </para>
    /// <para>
    /// 仅依赖 <see cref="File.Exists(string)"/> + <see cref="File.ReadAllBytes(string)"/> +
    /// <see cref="FileStream"/>，全部在已确认存在的 API 集合里。
    /// </para>
    /// </summary>
    public sealed class PluginConfig
    {
        private static readonly TaggedLogger Log = new TaggedLogger("PluginConfig");

        private readonly string _path;
        private readonly Dictionary<string, string> _values =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private bool _dirty;

        public PluginConfig(string path)
        {
            _path = path ?? throw new ArgumentNullException(nameof(path));
            Load();
        }

        public string Get(string key, string fallback)
        {
            if (string.IsNullOrEmpty(key)) return fallback;
            string v;
            if (_values.TryGetValue(key, out v))
                return v;

            // 不存在则写入默认值，方便用户编辑
            _values[key] = fallback ?? string.Empty;
            _dirty = true;
            return fallback;
        }

        public KeyCode GetKeyCode(string key, KeyCode fallback)
        {
            var raw = Get(key, fallback.ToString());
            return EnumParser.Parse(raw, fallback);
        }

        public void Save()
        {
            if (!_dirty) return;

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# JinguCheat configuration");
                sb.AppendLine("# 格式: key=value，# 起为注释");
                sb.AppendLine();
                foreach (var kv in _values)
                {
                    sb.Append(kv.Key).Append('=').Append(kv.Value).Append("\r\n");
                }

                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                using (var fs = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    fs.Write(bytes, 0, bytes.Length);
                }
                _dirty = false;
            }
            catch (Exception ex)
            {
                Log.Exception("保存配置失败: " + _path, ex);
            }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_path))
                {
                    _dirty = true; // 触发 Save 写出默认模板
                    return;
                }

                var bytes = File.ReadAllBytes(_path);
                var text = Encoding.UTF8.GetString(bytes);

                using (var reader = new StringReader(text))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        line = line.Trim();
                        if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;

                        var k = line.Substring(0, eq).Trim();
                        var v = line.Substring(eq + 1).Trim();
                        if (k.Length > 0)
                            _values[k] = v;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Exception("读取配置失败，使用默认值: " + _path, ex);
            }
        }
    }
}
