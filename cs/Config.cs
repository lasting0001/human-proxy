// Config.cs - 参数体系与 ini 配置
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace HumanProxy
{
    public sealed class ProxyConfig
    {
        // ---- 对外参数(6 项) ----
        public bool HumanProxy = true;      // 总开关
        public int HumanLevel = 70;         // 拟人强度 0..100
        public int HumanStyle = 50;         // 棋风 0..100
        public int HumanNoise = 30;         // 随机性 0..100
        public string EnginePath = "";
        public string LogFile = "";

        // ---- 基础设施 ----
        public int MultiPvMax = 16;
        public double BetaScale = 1.0;     // 标定旋钮(ini only)
        public double LambdaScale = 1.0;   // 标定旋钮(ini only)
        public int StartTimeoutMs = 10000;
        public int EngineDepth = 0;        // 内置引擎搜索深度上限; 0 = 不限制
        public int MoveOverhead = 30;
        public int ResponseDelayMs = 0;    // 固定基础延时(ms)
        public int ResponseDelayMinMs = 0; // 额外随机延时下界(ms)
        public int ResponseDelayMaxMs = 0; // 额外随机延时上界(ms)
        public bool DecisionTrace = false;
        public bool PreferExternalData = true;
        public int RandomSeed = 0;
        public bool PersistOptions = false;
        public string LogLevel = "info";
        public string IniPath = "";

        public static readonly string[] OwnOptionNames = new string[]
        {
            "HumanProxy", "HumanLevel", "HumanStyle", "HumanNoise", "HumanEnginePath", "HumanLogFile",
            "EngineDepth", "ResponseDelayMinMs", "ResponseDelayMaxMs"
        };

        /// 额外随机延时区间(自动纠正 t1 > t2 的写法, 返回闭区间 [lo, hi])
        public int DelayLo { get { return Math.Min(ResponseDelayMinMs, ResponseDelayMaxMs); } }
        public int DelayHi { get { return Math.Max(ResponseDelayMinMs, ResponseDelayMaxMs); } }

        // ---- 派生量(§5.8.2) ----
        public double L { get { return Clamp01(HumanLevel / 100.0); } }
        public double N { get { return Clamp01(HumanNoise / 100.0); } }
        public double S { get { return Clamp01(HumanStyle / 100.0); } }
        // 归一化温度: L=0 -> 24(近argmax), L=1 -> 2.0(实测人类基线); 曲线在中段平缓, 靠近 0 才急剧变尖锐
        public double Beta { get { return BetaScale * 2.0 * Math.Pow(12.0, (1.0 - L) * (1.0 - L)); } }
        public double Lambda { get { return LambdaScale * 3.2 * Math.Pow(L, 0.6); } }   // 实测: L=1 时 λ≈3.2 使 ECPL/熵同时贴近人类
        public int MultiPv { get { int k = (int)Math.Round(6 + 10 * L); if (k < 6) k = 6; if (k > MultiPvMax) k = MultiPvMax; return k; } }
        public double Rho { get { return 0.35 * N; } }
        public double Kappa { get { return 0.25 + 0.20 * (1.0 - L); } }
        public double TimeJitter { get { return 0.15 + 0.15 * N; } }

        static double Clamp01(double v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }

        /// 直通模式: 总开关关闭 或 Level=0
        public bool Passthrough { get { return !HumanProxy || HumanLevel <= 0; } }

        public bool TrySetOwn(string name, string value, out string error)
        {
            error = null;
            if (name == null) { error = "null option"; return false; }
            switch (name)
            {
                case "HumanProxy": HumanProxy = ParseBool(value); return true;
                case "HumanLevel": HumanLevel = ParseSpin(value, 0, 100, HumanLevel); return true;
                case "HumanStyle": HumanStyle = ParseSpin(value, 0, 100, HumanStyle); return true;
                case "HumanNoise": HumanNoise = ParseSpin(value, 0, 100, HumanNoise); return true;
                case "HumanEnginePath": EnginePath = value == null ? "" : value.Trim(); return true;
                case "HumanLogFile": LogFile = value == null ? "" : value.Trim(); return true;
                case "EngineDepth": EngineDepth = ParseSpin(value, 0, 64, EngineDepth); return true;
                case "ResponseDelayMinMs": ResponseDelayMinMs = ParseSpin(value, 0, 60000, ResponseDelayMinMs); return true;
                case "ResponseDelayMaxMs": ResponseDelayMaxMs = ParseSpin(value, 0, 60000, ResponseDelayMaxMs); return true;
            }
            error = "unknown own option";
            return false;
        }

        static bool ParseBool(string v)
        {
            if (string.IsNullOrEmpty(v)) return true;
            v = v.Trim().ToLowerInvariant();
            return v == "true" || v == "1" || v == "on" || v == "yes";
        }

        static double ParseFloat(string v, double dflt)
        {
            double x;
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return dflt;
            if (x < 0.01) x = 0.01;
            if (x > 100) x = 100;
            return x;
        }

        static int ParseSpin(string v, int min, int max, int dflt)
        {
            int x;
            if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return dflt;
            if (x < min) x = min;
            if (x > max) x = max;
            return x;
        }

        public static ProxyConfig Load(string iniPath)
        {
            ProxyConfig c = new ProxyConfig();
            c.IniPath = iniPath;
            if (!File.Exists(iniPath)) return c;
            try
            {
                string[] lines = File.ReadAllLines(iniPath, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i].Trim();
                    if (ln.Length == 0 || ln[0] == ';' || ln[0] == '#' || ln[0] == '[') continue;
                    int eq = ln.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = ln.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = ln.Substring(eq + 1);
                    int sc = v.IndexOf(';');
                    if (sc >= 0) v = v.Substring(0, sc);
                    v = v.Trim();
                    c.ApplyIni(k, v);
                }
            }
            catch { }
            return c;
        }

        void ApplyIni(string k, string v)
        {
            switch (k)
            {
                case "path": if (EnginePath.Length == 0) EnginePath = v; break;
                case "humanproxy": HumanProxy = ParseBool(v); break;
                case "humanlevel": HumanLevel = ParseSpin(v, 0, 100, HumanLevel); break;
                case "humanstyle": HumanStyle = ParseSpin(v, 0, 100, HumanStyle); break;
                case "humannoise": HumanNoise = ParseSpin(v, 0, 100, HumanNoise); break;
                case "multipvmax": MultiPvMax = ParseSpin(v, 1, 64, MultiPvMax); break;
                case "betascale": BetaScale = ParseFloat(v, BetaScale); break;
                case "lambdascale": LambdaScale = ParseFloat(v, LambdaScale); break;
                case "starttimeoutms": StartTimeoutMs = ParseSpin(v, 1000, 120000, StartTimeoutMs); break;
                case "moveoverhead": MoveOverhead = ParseSpin(v, 0, 5000, MoveOverhead); break;
                case "depth": case "enginedepth": EngineDepth = ParseSpin(v, 0, 64, EngineDepth); break;
                case "responsedelayms": ResponseDelayMs = ParseSpin(v, 0, 10000, ResponseDelayMs); break;
                case "responsedelayminms": case "delayminms": ResponseDelayMinMs = ParseSpin(v, 0, 60000, ResponseDelayMinMs); break;
                case "responsedelaymaxms": case "delaymaxms": ResponseDelayMaxMs = ParseSpin(v, 0, 60000, ResponseDelayMaxMs); break;
                case "decisiontrace": DecisionTrace = ParseBool(v); break;
                case "preferexternaldata": PreferExternalData = ParseBool(v); break;
                case "randomseed": RandomSeed = ParseSpin(v, 0, int.MaxValue, 0); break;
                case "persistoptions": PersistOptions = ParseBool(v); break;
                case "log": case "file": case "logfile": if (LogFile.Length == 0) LogFile = v; break;
                case "level": LogLevel = v.ToLowerInvariant(); break;
            }
        }

        /// 把当前拟人参数回写到 ini(保留其它行). 仅在 PersistOptions=1 时使用
        public void SaveOwn(string path)
        {
            try
            {
                List<string> lines = new List<string>();
                if (File.Exists(path)) lines.AddRange(File.ReadAllLines(path, Encoding.UTF8));
                Dictionary<string, string> kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                kv["HumanProxy"] = HumanProxy ? "1" : "0";
                kv["HumanLevel"] = HumanLevel.ToString(CultureInfo.InvariantCulture);
                kv["HumanStyle"] = HumanStyle.ToString(CultureInfo.InvariantCulture);
                kv["HumanNoise"] = HumanNoise.ToString(CultureInfo.InvariantCulture);
                kv["EngineDepth"] = EngineDepth.ToString(CultureInfo.InvariantCulture);
                kv["ResponseDelayMinMs"] = ResponseDelayMinMs.ToString(CultureInfo.InvariantCulture);
                kv["ResponseDelayMaxMs"] = ResponseDelayMaxMs.ToString(CultureInfo.InvariantCulture);
                List<string> done = new List<string>();
                for (int i = 0; i < lines.Count; i++)
                {
                    string ln = lines[i];
                    int eq = ln.IndexOf('=');
                    if (eq > 0 && ln.TrimStart().Length > 0 && ln.TrimStart()[0] != ';')
                    {
                        string k = ln.Substring(0, eq).Trim();
                        string v;
                        if (kv.TryGetValue(k, out v))
                        {
                            lines[i] = k + " = " + v;
                            done.Add(k);
                        }
                    }
                }
                foreach (KeyValuePair<string, string> e in kv)
                {
                    if (done.Contains(e.Key)) continue;
                    lines.Add(e.Key + " = " + e.Value);
                }
                File.WriteAllLines(path, lines.ToArray(), Encoding.UTF8);
            }
            catch { }
        }

        public string OwnOptionLines()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("option name HumanProxy type check default ").Append(HumanProxy ? "true" : "false").Append('\n');
            sb.Append("option name HumanLevel type spin default 70 min 0 max 100\n");
            sb.Append("option name HumanStyle type spin default 50 min 0 max 100\n");
            sb.Append("option name HumanNoise type spin default 30 min 0 max 100\n");
            sb.Append("option name HumanEnginePath type string default ").Append(string.IsNullOrEmpty(EnginePath) ? "<auto>" : EnginePath).Append('\n');
            sb.Append("option name HumanLogFile type string default ").Append(string.IsNullOrEmpty(LogFile) ? "<empty>" : LogFile).Append('\n');
            sb.Append("option name EngineDepth type spin default ").Append(EngineDepth.ToString(CultureInfo.InvariantCulture)).Append(" min 0 max 64\n");
            sb.Append("option name ResponseDelayMinMs type spin default ").Append(ResponseDelayMinMs.ToString(CultureInfo.InvariantCulture)).Append(" min 0 max 60000\n");
            sb.Append("option name ResponseDelayMaxMs type spin default ").Append(ResponseDelayMaxMs.ToString(CultureInfo.InvariantCulture)).Append(" min 0 max 60000\n");
            return sb.ToString();
        }
    }
}
