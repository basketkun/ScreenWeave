using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Input;

namespace ScreenWeave;

class Overlay : Window {
    [DllImport("user32")]static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int height,uint flags);
    protected Overlay(){
        ShowInTaskbar=false;ShowActivated=false;Topmost=true;WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;
        AllowsTransparency=true;Background=new SolidColorBrush(Color.FromArgb(1,0,0,0));Width=2;Height=2;
    }
    protected void Position(int x,int y,int w,int h){
        if(!IsVisible)Show();
        SetWindowPos(new WindowInteropHelper(this).Handle,new IntPtr(-1),x,y,w,h,0x0010|0x0040);
    }
}
sealed class IdleCursor : Overlay {
    public IdleCursor(){Cursor=Cursors.None;ForceCursor=true;}
    public void Place(){
        var p=System.Windows.Forms.Cursor.Position;Position(p.X-6,p.Y-6,13,13);
    }
}
