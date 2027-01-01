using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Hermes.Codex.Tests;

/// <summary>A static stand-in prints fixed results only. It never uses an actual account or network.</summary>
public sealed class CodexProcessFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("HermesProbe-");
    internal string Image => Path.Join(_root.FullName, "fixture");
    internal bool Supported { get; }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint User();

    public CodexProcessFixture()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64) ||
            User() == 0 || !File.Exists("/usr/bin/bwrap") || !File.Exists("/usr/bin/cc") ||
            !Directory.EnumerateFiles("/usr/lib", "libc.a", new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true
            }).Any()) return;
        File.WriteAllText(Path.Join(_root.FullName, "fixture.c"), Source);
        if (!Execute("/usr/bin/cc", "-static", "-O1", "-o", "fixture", "fixture.c"))
            throw new InvalidOperationException("The synthetic Codex fixture did not compile.");
        Supported = Execute("/usr/bin/bwrap", "--unshare-all", "--unshare-user", "--disable-userns",
            "--assert-userns-disabled", "--die-with-parent", "--new-session",
            "--clearenv", "--ro-bind", Image, "/fixture", "/fixture", "probe");
    }

    private bool Execute(string file, params string[] arguments)
    {
        ProcessStartInfo start = new(file)
        {
            WorkingDirectory = _root.FullName, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, RedirectStandardInput = true
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin";
        start.Environment["TMPDIR"] = _root.FullName;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        child.StandardInput.Close();
        if (!child.WaitForExit(15000))
        {
            child.Kill(entireProcessTree: true);
            return false;
        }
        return child.ExitCode == 0;
    }

    public void Dispose() => _root.Delete(true);

    private const string Source = """
        #include <stdlib.h>
        #include <stdio.h>
        #include <string.h>
        #include <sys/stat.h>
        #include <unistd.h>
        #include <fcntl.h>
        #include <dirent.h>
        extern char **environ;
        static int empty(const char *path) {
          DIR *folder=opendir(path); if(!folder) return 0;
          struct dirent *entry; int ok=1;
          while((entry=readdir(folder))) if(strcmp(entry->d_name,".") && strcmp(entry->d_name,"..")) ok=0;
          closedir(folder); return ok;
        }
        static void note(const char *path) {
          int fd=open(path, O_WRONLY|O_CREAT|O_APPEND,0600);
          if(fd>=0) { if(write(fd,".",1)!=1) _exit(40); close(fd); }
        }
        static int env(const char *key,const char *expected) {
          const char *value=getenv(key);return value && !strcmp(value,expected);
        }
        int main(int n, char **args) {
          if(n==2 && !strcmp(args[1],"probe")) return 0;
          char name[256];
          if (!getcwd(name,256) || strcmp(name,"/work") || !empty("/work") ||
              !empty("/home/hermes") || !empty("/tmp") || !empty("/data/skills") ||
              !empty("/data/plugins") || !empty("/data/tmp") || gethostname(name,256) || strcmp(name,"hermes"))
            return 31;
          if (!env("HOME","/home/hermes") || !env("CODEX_HOME","/data") ||
              !env("PATH","/usr/bin") || !env("TMPDIR","/tmp") || !env("LANG","C.UTF-8")) return 32;
          if(getenv("PWD") && !env("PWD","/work")) return 39;
          for(char **e=environ;*e;e++) {
            if(strncmp(*e,"HOME=",5) && strncmp(*e,"CODEX_HOME=",11) && strncmp(*e,"TMPDIR=",7)
               && strncmp(*e,"PATH=",5) && strncmp(*e,"LANG=",5) && strncmp(*e,"PWD=",4)) return 33;
          }
          if (!access("/usr/bin/sh",F_OK) || !access("/etc/passwd",F_OK) || !access("/etc/hosts",F_OK) ||
              !access("/etc/resolv.conf",F_OK) || !access("/etc/ssl",F_OK) || !access("/owner",F_OK) ||
              !access("/data/owner",F_OK) || !access("/data/workspace.md",F_OK) || !access("/workspace.md",F_OK) ||
              !access("/proc/1/root/etc/passwd",F_OK) || !access("/proc/1/root/etc/hosts",F_OK)) return 34;
          for(int i=3;i<256;i++) if(fcntl(i,F_GETFD)!=-1) return 35;
          if(n<3 || strcmp(args[0],"/usr/bin/codex") || strcmp(args[1],"app-server")) return 36;
          const char *pairs[]={"--forced-login-method","chatgpt","--listen","stdio://",
            "-c","cli_auth_credentials_store=\"file\"","-c","web_search=\"disabled\"","-c","approval_policy=\"never\"",
            "-c","sandbox_mode=\"read-only\"","-c","model_provider=\"openai\"","-c","analytics.enabled=false",
            "-c","feedback.enabled=false","-c","check_for_update_on_startup=false","-c","project_doc_max_bytes=0",
            "--disable","shell_tool","--disable","unified_exec","--disable","shell_snapshot","--disable","apps",
            "--disable","plugins","--disable","multi_agent","--disable","hooks","--disable","external_agent_memory_import",
            "--disable","skill_mcp_dependency_install","--disable","code_mode","--disable","memories"};
          if(n!=2+sizeof(pairs)/sizeof(*pairs))return 37;
          for(int i=2;i<n;i++)if(strcmp(args[i],pairs[i-2]))return 38;
          puts("isolated");fflush(stdout);
          int ch;
          while ((ch=getchar())!=EOF) {
            switch(ch) {
              case 'q': return 17;
              case 'c': note("/data/config.toml"); break;
              case 'w': note("/data/.sandbox_migration"); note("/data/skills/temporary"); break;
              case 's': for(int i=0;i<131072;i++) fputs("discarded;",stderr); break;
              case 'i': puts("waiting");fflush(stdout);sleep(40);return 0;
              case 'f':
                if(fork()==0) { for(int i=0;i<300;i++){note("/data/installation_id");usleep(20000);}return 0; }
                break;
            }
            puts("ok");fflush(stdout);
          }
          return 0;
        }
        """;
}
