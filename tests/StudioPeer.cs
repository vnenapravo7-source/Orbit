// Optional Windows integration test. Compile the Studio sources plus this
// file with /unsafe /main:StudioPeerTest. In a private directory run copies
// named studio.exe <id> server, other.exe <id> wrong and camera.exe <id> client.
// No camera, microphone, desktop capture or global hotkeys are started.
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

static class StudioPeerTest
{
    sealed class TestPath : Orbit
    {
        internal static void Use(string path){Root=path;}
    }
    static void Expect(byte code,int expected)
    {
        int reply=MediaPeer.Exchange("studio",new[]{code});
        if(reply!=expected)throw new Exception("Unexpected reply "+reply+" to "+code);
        Console.WriteLine("Camera command {0} -> {1}",code,reply);
    }
    [STAThread] static void Main(string[] args)
    {
        if(args.Length!=2)throw new ArgumentException("Expected hub id and test role");
        string path=AppDomain.CurrentDomain.BaseDirectory;
        string role=args[1];
        // Never talk to an installed module or write to an existing profile.
        if(!File.Exists(Path.Combine(path,"test-only.studio-peer")) ||
           !Directory.Exists(path) || !Path.GetFullPath(path).StartsWith(
              Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the three test executables in a new private TEMP subdirectory.");
        if(role=="server")
        {
            string root=Path.Combine(path,Guid.NewGuid().ToString("N"));
            TestPath.Use(root);
            Application.EnableVisualStyles();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Tool.CheckGestureCommands(root);
            Directory.Delete(root,false);
        }
        else if(role=="client")
        {
            // Exercise the transition between consecutive pipe instances.
            for(int i=0;i<80;i++)Expect(99,0);
            Expect(3,0);
            Expect(1,1);
            Expect(1,0);
            Expect(3,1);
            Expect(3,0);
            Expect(1,1);
            Expect(3,1);
            Console.WriteLine("StudioPeer client OK");
        }
        else if(role=="wrong")
        {
            try { MediaPeer.Exchange("studio",new byte[]{1}); }
            catch(Exception e)
            {
                Exception reason=e.GetBaseException();
                if(!(reason is IOException || reason is TimeoutException))throw;
                Console.WriteLine("Unknown process rejected: "+reason.Message);
                return;
            }
            throw new Exception("Unrecognised client reached the command handler");
        }
        else throw new ArgumentException("Unknown test role");
    }
}

partial class Tool
{
    internal static void CheckGestureCommands(string root)
    {
        if(!String.Equals(Path.GetDirectoryName(FileName),root,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Studio profile must be isolated");
        using(var form=new Tool())
        using(var guard=new System.Windows.Forms.Timer{Interval=80})
        {
            form.Folder=root;
            form.sound.Checked=form.system.Checked=false;
            form.cameras.SelectedIndex=0;
            form.delay.SelectedIndex=3;
            form.screens=new[]{Screen.PrimaryScreen}; // No enumeration of media devices.
            var hwnd=form.Handle;
            var expected=new[]{3,1,1,3,3,1,3};
            var active=new[]{false,true,true,false,false,true,false};
            int handled=0;
            string failure=null;
            long done=-1;
            var time=Stopwatch.StartNew();
            using(var service=new StudioCommands(form,delegate(int command)
            {
                if(handled>=expected.Length || command!=expected[handled])
                {failure="wrong process, code or order";return false;}
                bool accepted=form.Accept(command);
                // Stop synchronously on the UI thread, before another tick
                // can run. Test actual preparation and cancellation only.
                form.ticker.Stop();
                if(form.countdownActive!=active[handled] || form.recording!=null ||
                   form.sound.Checked || form.system.Checked ||
                   form.countdownActive && (form.capture!=Screen.PrimaryScreen.Bounds ||
                     form.camera!=-1 || form.countdownSeconds<3 || !form.details.Contains("Коза")))
                    failure="invalid state after command "+command;
                if(++handled==expected.Length)done=time.ElapsedMilliseconds;
                return accepted;
            },message=>failure=message))
            {
                guard.Tick+=delegate
                {
                    if(failure!=null || done>=0 && time.ElapsedMilliseconds-done>350 || time.ElapsedMilliseconds>18000)
                        Application.ExitThread();
                };
                guard.Start();
                Console.WriteLine("Server ready");
                Application.Run();
                if(failure!=null)throw new InvalidOperationException(failure);
                if(handled!=expected.Length || form.countdownActive || form.recording!=null)
                    throw new Exception("Incomplete sequence: "+handled);
            }
            form.Shutdown();
            Console.WriteLine("StudioPeer server OK");
        }
    }
}
