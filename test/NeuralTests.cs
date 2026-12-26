// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;

namespace Aurora
{
    static class NeuralTests
    {
        static int checks;
        static void Assert(bool condition,string name)
        {if(!condition)throw new Exception("Neural: "+name);checks++;}
        static string Result(int n)
        {return "12:34:56:789 [1234] | INFO | [DLSS 5 Neural Rendering] DLSS5 Generic: inline feature 18 evaluation succeeded (count="+n+", NR input 2572x1446 (guides 2572x1446), output 2572x1446, 1 stack pass(es) [native])";}
        static void Line(string file,int n){File.AppendAllText(file,Result(n)+"\r\n");}
        static void Setting(string file,string text,int write)
        {
            File.WriteAllText(file,"[RenoDX.DLSS5]\r\n"+text+"\r\n");
            File.SetLastWriteTimeUtc(file,new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc).AddSeconds(write));
        }
        static void Has(NeuralRun run,int count,string label)
        {Assert(run.Verified && run.State.Contains("记录 "+count+" 帧") && run.State.Contains("最近日志确认"),label);}
        public static int Run()
        {
            checks=0;
            var dir=Path.Combine(Path.GetTempPath(),"aurora-neural-test-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string ini=Path.Combine(dir,"ReShade.ini"),log=Path.Combine(dir,"ReShade.log"),feed=Path.Combine(dir,"dlss5-feed.cfg");
                const string original="work_resolution=100\r\n";
                File.WriteAllText(feed,original);
                Setting(ini,"NeuralUplift=1",1);
                File.WriteAllText(log,Result(60)+"\r\n"+Result(61).Substring(0,100));
                double time=0;
                using(var run=new NeuralRun(67,dir,()=>time))
                {
                    run.Poll();Assert(!run.Verified && !run.Disabled,"old complete line must not confirm new child");
                    File.AppendAllText(log,Result(61).Substring(100)+"\r\n");run.Poll();
                    Assert(!run.Verified,"old half line completed after boundary");
                    string fresh=Result(120);
                    File.AppendAllText(log,fresh.Substring(0,170));run.Poll();Assert(!run.Verified,"new half line no confirmation");
                    File.AppendAllText(log,fresh.Substring(170));run.Poll();Assert(!run.Verified,"new line requires terminator");
                    File.AppendAllText(log,"\r\n");run.Poll();Has(run,120,"complete new line");
                    run.Poll();Has(run,120,"latest sampled evidence remains while configuration is unchanged");
                    Setting(ini,"NeuralUplift=0",2);run.Poll();
                    Assert(run.Disabled && !run.Verified && run.State.Contains("已关闭"),"observed disable clears verification");
                    Line(log,121);run.Poll();Assert(!run.Verified,"disabled even with log success");
                    time=100;Assert(run.ConfirmationTimedOut,"unconfirmed timeout is bounded");
                    Setting(ini,"NeuralUplift=1",3);run.Poll();
                    Assert(!run.Disabled && !run.Verified && !run.ConfirmationTimedOut,"reenable starts its own wait");
                    run.Poll();Assert(!run.Verified,"reenable cannot promote previous line");
                    File.AppendAllText(log,"ordinary new message\r\n");run.Poll();
                    Assert(!run.Verified,"ordinary appended line is not evidence");
                    Line(log,122);run.Poll();Has(run,122,"fresh success after reenable");
                    Setting(ini,"NeuralUplift=1",4);run.Poll();
                    Assert(!run.Verified,"same value but edited configuration may conceal unobserved toggle");
                    Line(log,123);run.Poll();Has(run,123,"new confirmation after config edit");
                    Setting(ini,"NeuralUplift=1\r\nNeuralUplift=bad",5);Line(log,124);run.Poll();
                    Assert(!run.Disabled && !run.Verified && run.State.Contains("配置未知"),"duplicate or malformed setting is unknown");
                    Setting(ini,"NeuralUplift=1",6);run.Poll();Assert(!run.Verified,"unknown to on requires new evidence");
                    Line(log,125);run.Poll();Has(run,125,"verified after configuration recovered");

                    // Replacement with a copy of all prior success lines must not resurrect one.
                    string old=Path.Combine(dir,"prior.log");File.Move(log,old);File.Copy(old,log);
                    run.Poll();Assert(!run.Verified,"rotated stale file ignored");
                    Line(log,126);run.Poll();Has(run,126,"fresh success after rotation");
                    // Truncation to a stale line is a new baseline, not a new success.
                    File.WriteAllText(log,Result(30)+"\r\n");run.Poll();Assert(!run.Verified,"truncated log");
                    Line(log,127);run.Poll();Has(run,127,"fresh success after truncation");
                    // Length alone is insufficient if a writer truncates and immediately regrows.
                    File.WriteAllText(log,Result(31)+"\r\n"+Result(128)+"\r\n");run.Poll();
                    Assert(!run.Verified,"same-length in-place rewrite");
                    Line(log,129);run.Poll();Has(run,129,"fresh success after rewrite");
                    using(var locked=new FileStream(log,FileMode.Open,FileAccess.Read,FileShare.None))
                    {run.Poll();Assert(!run.Verified,"unreadable log does not claim success");}
                    run.Poll();Assert(!run.Verified,"recovery after unreadable log baselines");
                    Line(log,130);run.Poll();Has(run,130,"new evidence after readable log");
                    string away=Path.Combine(dir,"away.log");File.Move(log,away);run.Poll();Assert(!run.Verified,"missing log");
                    File.Move(away,log);run.Poll();Assert(!run.Verified,"returning prior identity does not confirm");
                    Line(log,131);run.Poll();Has(run,131,"new evidence after returning file");
                    // Read failure must not keep extending the timer on every poll.
                    time=150;
                    using(var locked=new FileStream(ini,FileMode.Open,FileAccess.Read,FileShare.None))
                    {
                        run.Poll();Assert(!run.Verified && run.State.Contains("配置未知"),"unreadable configuration");
                        time=180;run.Poll();Assert(!run.ConfirmationTimedOut,"grace from lost verification");
                        time=196;run.Poll();Assert(run.ConfirmationTimedOut,"repeated unknown stays bounded");
                    }
                    run.Poll();Assert(!run.Verified && run.ConfirmationTimedOut,"unknown recovery does not indefinitely reset deadline");
                    Line(log,132);run.Poll();Has(run,132,"later real evidence is verifiable");
                }
                Assert(File.ReadAllText(feed)==original,"managed working proportion restoration");
                // New process while the old file is still present.
                using(var next=new NeuralRun(80,dir,()=>time))
                {
                    next.Poll();Assert(!next.Verified,"new process generation starts clean");
                    Line(log,1);next.Poll();Has(next,1,"new process count can restart from one");
                }
                // Absent log at launch: a genuinely newly created file can be accepted;
                // an old renamed file, even if absent at the boundary, cannot.
                string newDir=Path.Combine(dir,"new");Directory.CreateDirectory(newDir);
                string newIni=Path.Combine(newDir,"ReShade.ini"),newLog=Path.Combine(newDir,"ReShade.log"),newFeed=Path.Combine(newDir,"dlss5-feed.cfg");
                Setting(newIni,"NeuralUplift=1",7);File.WriteAllText(newFeed,original);
                string stale=Path.Combine(newDir,"previous.log");File.WriteAllText(stale,Result(900)+"\r\n");
                File.SetCreationTimeUtc(stale,new DateTime(2020,1,1,0,0,0,DateTimeKind.Utc));
                using(var next=new NeuralRun(67,newDir,()=>time))
                {
                    next.Poll();Assert(!next.Verified,"absent startup log");
                    File.Move(stale,newLog);next.Poll();Assert(!next.Verified,"old renamed file after absent startup boundary");
                    Line(newLog,1);next.Poll();Has(next,1,"fresh appended line after stale rename");
                }
                string cleanDir=Path.Combine(dir,"clean");Directory.CreateDirectory(cleanDir);
                string cleanIni=Path.Combine(cleanDir,"ReShade.ini"),cleanLog=Path.Combine(cleanDir,"ReShade.log"),cleanFeed=Path.Combine(cleanDir,"dlss5-feed.cfg");
                Setting(cleanIni,"NeuralUplift=1",8);File.WriteAllText(cleanFeed,original);
                using(var next=new NeuralRun(67,cleanDir,()=>time))
                {
                    next.Poll();File.WriteAllText(cleanLog,Result(1)+"\r\n");
                    File.SetCreationTimeUtc(cleanLog,DateTime.UtcNow.AddSeconds(1));
                    File.SetLastWriteTimeUtc(cleanLog,DateTime.UtcNow.AddSeconds(1));
                    next.Poll();Has(next,1,"new file created after absent process boundary");
                }
            }
            finally {Directory.Delete(dir,true);}
            Console.WriteLine("PASS "+checks+" Neural checks");
            return checks;
        }
    }
}

