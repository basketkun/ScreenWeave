using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;
using System.Text.Json.Nodes;
using System.Windows.Controls.Primitives;
namespace ScreenWeave;
static class UI {
    public static Brush B(string c)=>new SolidColorBrush((Color)ColorConverter.ConvertFromString(c));
    static bool NightMode(){
        try{return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","AppsUseLightTheme",1) is int n&&n==0;}
        catch{return false;}
    }
    internal static bool Dark=NightMode();
    internal static void ThemeChanged(){Dark=NightMode();}
    [DllImport("dwmapi")]static extern int DwmSetWindowAttribute(IntPtr h,int attr,ref int value,int size);
    internal static void ApplyFrame(Window w){
        var handle=new WindowInteropHelper(w).Handle;if(handle==IntPtr.Zero)return;
        int val=Dark?1:0;DwmSetWindowAttribute(handle,20,ref val,4);
    }
    static Brush Tone(string light,string dark)=>B(Dark?dark:light);
    public static Brush Ink=>Tone("#20232B","#F3F4F8");
    public static Brush Muted=>Tone("#686F7E","#B1B7C3");
    public static Brush Accent=>Tone("#1268DF","#77B5FF");
    public static Brush Fill=>Tone("#1268DF","#1268DF");
    public static Brush AccentLight=>Tone("#E4EEFD","#203D61");
    public static Brush Side=>Tone("#EDF0F6","#191B20");
    public static Brush Page=>Tone("#F8F8FA","#101216");
    public static Brush Tile=>Tone("#FFFFFF","#21242A");
    public static Brush Line=>Tone("#E1E4E9","#34383F");
    public static Brush Dot=>Tone("#E1E5ED","#343941");
    public static Brush Good=>Tone("#128456","#67DF9C");
    public static readonly FontFamily Font=new("Segoe UI Variable, Microsoft YaHei UI");
    public static TextBlock Text(string s,double size=14,Brush? fg=null,bool bold=false){
        return new TextBlock{Text=s,FontFamily=Font,FontSize=size,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,
            Foreground=fg??Ink,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};
    }
    public static TextBlock Hint(string s){var t=Text(s,12,Muted);t.TextWrapping=TextWrapping.Wrap;t.LineHeight=19;return t;}
    public static StackPanel Stack(bool horizontal=false)=>new(){Orientation=horizontal?Orientation.Horizontal:Orientation.Vertical};
    public static Border Card(UIElement child,double pad=0,int margin=12)=>new(){Child=child,Background=Tile,CornerRadius=new(14),BorderThickness=new(1),BorderBrush=Line,Padding=new(pad),Margin=new(0,0,0,margin)};
    public static Grid Split(UIElement left,UIElement? right=null,double gap=8){
        var g=new Grid();g.ColumnDefinitions.Add(new ColumnDefinition{Width=new(1,GridUnitType.Star)});
        g.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});g.Children.Add(left);
        if(right!=null){
            if(right is FrameworkElement el){el.VerticalAlignment=VerticalAlignment.Center;el.Margin=new(gap,0,0,0);}
            Grid.SetColumn(right,1);g.Children.Add(right);
        }return g;
    }
    public static Border Row(string title,string hint,UIElement? action=null,string glyph="\uE7F4",string color="#1D7AEE",bool border=false){
        var words=Stack();words.VerticalAlignment=VerticalAlignment.Center;
        words.Children.Add(Text(title,14,Ink,true));if(hint.Length>0){var h=Hint(hint);h.Margin=new(0,3,0,0);words.Children.Add(h);}
        var icon=Text(glyph,16,Brushes.White);icon.FontFamily=new("Segoe Fluent Icons, Segoe MDL2 Assets");icon.HorizontalAlignment=HorizontalAlignment.Center;
        var badge=new Border{Width=30,Height=30,CornerRadius=new(8),Background=B(color),Child=icon,Margin=new(0,0,12,0),VerticalAlignment=VerticalAlignment.Center};
        var lead=new DockPanel();DockPanel.SetDock(badge,Dock.Left);lead.Children.Add(badge);lead.Children.Add(words);
        return new Border{Padding=new(17,11,17,11),MinHeight=60,Child=Split(lead,action,18),BorderThickness=new(0,border?1:0,0,0),BorderBrush=Line};
    }
    public static TextBlock Heading(string title){var h=Text(title,13,Muted,true);h.Margin=new(2,7,0,10);return h;}
    public static Button Button(string caption,Action action,bool filled=false,bool small=false){
        var b=new Button{Content=caption,Foreground=filled?Brushes.White:Accent,Background=filled?Fill:AccentLight,BorderThickness=new(0),FontFamily=Font,
            FontSize=small?12:13.5,FontWeight=FontWeights.Medium,Padding=new(small?10:15,6,small?10:15,6),MinHeight=small?29:34,Cursor=Cursors.Hand};
        var factory=new FrameworkElementFactory(typeof(Border));factory.SetValue(Border.CornerRadiusProperty,new CornerRadius(9));
        factory.SetValue(Border.BackgroundProperty,new TemplateBindingExtension(Control.BackgroundProperty));
        factory.SetValue(Border.PaddingProperty,new TemplateBindingExtension(Control.PaddingProperty));
        var content=new FrameworkElementFactory(typeof(ContentPresenter));content.SetValue(FrameworkElement.VerticalAlignmentProperty,VerticalAlignment.Center);
        content.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Center);factory.AppendChild(content);
        var t=new ControlTemplate(typeof(Button)){VisualTree=factory};
        foreach(var pair in new[]{(UIElement.IsMouseOverProperty,true,.84),(UIElement.IsEnabledProperty,false,.44),(ButtonBase.IsPressedProperty,true,.64)}){
            var trigger=new Trigger{Property=pair.Item1,Value=pair.Item2};trigger.Setters.Add(new Setter(UIElement.OpacityProperty,pair.Item3));t.Triggers.Add(trigger);
        }
        b.Template=t;b.Click+=(_,_)=>action();return b;
    }
    public static ToggleButton Toggle(string name,bool value,Action<bool> action,bool enabled=true){
        var sw=new ToggleButton{Width=46,Height=26,IsChecked=value,IsEnabled=enabled,Cursor=Cursors.Hand,FocusVisualStyle=null};
        System.Windows.Automation.AutomationProperties.SetName(sw,name);
        var frame=new FrameworkElementFactory(typeof(Border));frame.Name="track";frame.SetValue(Border.CornerRadiusProperty,new CornerRadius(14));
        frame.SetValue(Border.BackgroundProperty,Tone("#C7CAD2","#515966"));frame.SetValue(Border.PaddingProperty,new Thickness(3));
        var handle=new FrameworkElementFactory(typeof(Border));handle.Name="knob";handle.SetValue(Border.CornerRadiusProperty,new CornerRadius(11));
        handle.SetValue(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Left);handle.SetValue(FrameworkElement.WidthProperty,20.0);handle.SetValue(Border.BackgroundProperty,Brushes.White);frame.AppendChild(handle);
        var template=new ControlTemplate(typeof(ToggleButton)){VisualTree=frame};
        var active=new Trigger{Property=ToggleButton.IsCheckedProperty,Value=true};
        active.Setters.Add(new Setter(Border.BackgroundProperty,Fill,"track"));active.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty,HorizontalAlignment.Right,"knob"));template.Triggers.Add(active);
        var off=new Trigger{Property=UIElement.IsEnabledProperty,Value=false};off.Setters.Add(new Setter(UIElement.OpacityProperty,0.38));template.Triggers.Add(off);
        var focus=new Trigger{Property=UIElement.IsKeyboardFocusedProperty,Value=true};focus.Setters.Add(new Setter(Border.BorderBrushProperty,Ink,"track"));focus.Setters.Add(new Setter(Border.BorderThicknessProperty,new Thickness(1),"track"));template.Triggers.Add(focus);
        sw.Template=template;sw.Click+=(_,_)=>action(sw.IsChecked==true);return sw;
    }
    public static Button Menu(string name,IEnumerable<(string,Action)> options,bool enabled=true){
        var pairs=options.ToList();
        var btn=Button(name+"   ⌄",()=>{});btn.MaxWidth=210;btn.IsEnabled=enabled&&pairs.Count>0;
        btn.Click+=(_,_)=>{
            var pop=new ContextMenu{PlacementTarget=btn,Placement=PlacementMode.Bottom,FontFamily=Font,MinWidth=150,Padding=new(4)};
            foreach(var item in pairs){var entry=new MenuItem{Header=item.Item1,Padding=new(8,6,8,6)};entry.Click+=(_,_)=>item.Item2();pop.Items.Add(entry);}pop.IsOpen=true;
        };return btn;
    }
    public static string Icon(string platform)=>platform=="Android"?"\uE70A":platform=="macOS"?"\uE977":"\uE7F4";
}
