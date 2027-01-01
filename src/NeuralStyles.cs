// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Aurora
{
    // Integer hundredths avoid regional decimal separators and slider rounding drift.
    static class NeuralStyles
    {
        public static readonly string[] Names={"沿用插件","纯净护脸","人物精修","写实电影","自定义"};
        public static readonly string[] Loads={"均衡","画质优先","低占用"};
        internal static readonly string[] Labels={"渲染强度","全局光照","人物质感","场景细节","局部暗影"};
        internal static readonly int[] Min={10,20,-50,20,0,0,0,0};
        internal static readonly int[] Max={100,120,80,100,80,100,1,1};
        static readonly string[] Keys={"NRIntensity","NRGlobalTone","NRSkinStructure","NRLocalStructure",
            "NRLocalTone","NRColorStrength","NRAutoMask","NRUICorrection"};
        static readonly int[][] Presets={
            null,new[]{55,85,0,65,20,85,1,1},new[]{68,95,30,78,22,90,1,1},new[]{80,100,45,88,35,95,1,1}
        };
        internal static void Normalize(Preferences p)
        {
            if(p.NeuralLoad<0 || p.NeuralLoad>=Loads.Length)p.NeuralLoad=0;
            if(p.NeuralStyle<0 || p.NeuralStyle>=Names.Length)p.NeuralStyle=0;
            var v=p.NeuralValues;
            if(v==null || v.Length!=Keys.Length || v.Where((n,i)=>n<Min[i] || n>Max[i]).Any())
            {
                p.NeuralValues=null;
                if(p.NeuralStyle==4)p.NeuralStyle=2;
            }
        }
        internal static int[] Values(Preferences p)
        {
            return (int[])(p.NeuralStyle==4?p.NeuralValues:Presets[p.NeuralStyle==0?2:p.NeuralStyle]).Clone();
        }
        internal static string Apply(string ini,Preferences p)
        {
            if(p==null || p.NeuralStyle==0)return ini;
            var v=Values(p);
            var fields=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase){{"NRStyle","1"}};
            for(int i=0;i<Keys.Length;i++)
                fields.Add(Keys[i],(v[i]/(i<6?100.0:1)).ToString("0.##",Json.Invariant));
            string nl=ini.Contains("\r\n")?"\r\n":"\n";
            var lines=ini.Split(new[]{nl},StringSplitOptions.None).ToList();
            int start=lines.FindIndex(x=>String.Equals(x.Trim(),"[RenoDX.DLSS5]",StringComparison.OrdinalIgnoreCase));
            if(start<0)throw new IOException("缺少 RenoDX.DLSS5 配置段");
            if(lines.Skip(start+1).Any(x=>String.Equals(x.Trim(),"[RenoDX.DLSS5]",StringComparison.OrdinalIgnoreCase)))
                throw new IOException("RenoDX.DLSS5 配置段重复");
            int end=start+1;
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(;end<lines.Count && !lines[end].TrimStart().StartsWith("[");end++)
            {
                int i=lines[end].IndexOf('=');
                if(i<0)continue;
                string key=lines[end].Substring(0,i).Trim(),value;
                if(!fields.TryGetValue(key,out value))continue;
                if(!seen.Add(key))throw new IOException("DLSS 5 参数重复，请检查本机配置");
                lines[end]=key+"="+value;
            }
            lines.InsertRange(start+1,fields.Where(x=>!seen.Contains(x.Key)).Select(x=>x.Key+"="+x.Value));
            return String.Join(nl,lines);
        }
        static Dictionary<string,string> Tuning(string text)
        {
            var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            bool inside=false;
            foreach(string line in text.Split('\n'))
            {
                string trimmed=line.Trim();
                if(trimmed.StartsWith("["))inside=String.Equals(trimmed,"[RenoDX.DLSS5]",StringComparison.OrdinalIgnoreCase);
                int i=line.IndexOf('=');
                if(!inside || i<0)continue;
                string key=line.Substring(0,i).Trim();
                if(key=="NRStyle" || Keys.Contains(key))result[key]=line.Substring(i+1).Trim();
            }
            return result;
        }
        // ReShade rewrites the absolute cache path, whitespace and sometimes number
        // formatting on exit. Revert only fields still carrying our session's values.
        internal static string Revert(string original,string applied,string current)
        {
            if(original==applied)return current;
            if(applied==current)return original;
            var before=Tuning(original);
            var during=Tuning(applied);
            var lines=current.Split('\n').ToList();
            bool inside=false;
            for(int n=0;n<lines.Count;n++)
            {
                string line=lines[n],trimmed=line.Trim();
                if(trimmed.StartsWith("["))inside=String.Equals(trimmed,"[RenoDX.DLSS5]",StringComparison.OrdinalIgnoreCase);
                int i=line.IndexOf('=');
                if(!inside || i<0)continue;
                string key=line.Substring(0,i).Trim(),value,old;
                decimal actual,expected;
                if(!during.TryGetValue(key,out value) ||
                   !Decimal.TryParse(value,System.Globalization.NumberStyles.Float,Json.Invariant,out expected) ||
                   !Decimal.TryParse(line.Substring(i+1).Trim(),System.Globalization.NumberStyles.Float,Json.Invariant,out actual) ||
                   actual!=expected)continue;
                if(before.TryGetValue(key,out old))lines[n]=line.Substring(0,i+1)+old+(line.EndsWith("\r")?"\r":"");
                else lines.RemoveAt(n--);
            }
            return String.Join("\n",lines);
        }
        // Retain one exact rollback copy per distinct input, never overwrite a prior backup.
        internal static void WriteManaged(string file,string original,string value)
        {
            if(original==value)return;
            if(File.ReadAllText(file)!=original)throw new IOException("增强配置已被修改，请重试");
            string digest=Files.Sha(file);
            string backup=file+".aurora-"+digest.Substring(0,16)+".bak";
            if(!File.Exists(backup))File.Copy(file,backup,false);
            if(Files.Sha(backup)!=digest || File.ReadAllText(file)!=original)throw new IOException("增强配置备份校验失败");
            Files.Write(file,value);
        }
    }
}
