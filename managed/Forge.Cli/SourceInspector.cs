#if !PLAYER
using System.Drawing.Text;

namespace Forge;

internal sealed partial class Player
{
    // One immutable book per selection. No file IO, indexing or gameplay
    // callbacks while scrolling or painting the pinned declaration.
    sealed class CodePane(ProjectGraph.SourceBook book)
    {
        public const int Rows=25, Slots=13;
        public readonly ProjectGraph.SourceBook Book=book;
        public int Page, Top, Offset, First;
        public ProjectGraph.CodePage Current=>Book.Pages[Page];
        public void Jump(int index)
        {
            Page=index;
            First=Math.Clamp(First,Math.Max(0,index-Slots+1),index);
            Offset=0;
            Top=Math.Clamp(Current.Location.Line-5,0,Math.Max(0,Current.Lines.Length-Rows));
        }
        public void Scroll(int rows)=>Top=Math.Clamp(Top+rows,0,Math.Max(0,Current.Lines.Length-Rows));
        public void List(int rows)=>First=Math.Clamp(First+rows,0,Math.Max(0,Book.Pages.Length-Slots));
    }

    CodePane? sourcePane;

    void OpenSource()
    {
        if (host==null || sketch!=null || regionStart!=null) return;
        paused=true;
        contact.Cancel();
        controllers.Reset();
        dragging=false;
        Capture=false;
        Cursor=Cursors.Default;
        uint? id=measuring ? HitObject?.Id : selected;
        try
        {
            if (id==null) throw new ArgumentException();
            sourcePane=new(host.Source(World,id.Value.ToString()));
            sourcePane.Jump(0);
            Invalidate();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            Notice(Russian?"Для этого объекта нет доступных объявлений C#":"No C# declarations available for this object");
        }
    }

    void CloseSource()
    {
        if (sourcePane==null) return;
        sourcePane=null;
        if (measuring) Cursor=Cursors.Cross;
        controllers.Reset();
        Invalidate();
    }

    bool SourceKey(KeyEventArgs e)
    {
        if (sourcePane is not { } pane)
        {
            if (e.KeyCode!=Keys.F8 || host==null || sketch!=null) return false;
            e.SuppressKeyPress=true;
            OpenSource();
            return true;
        }
        e.SuppressKeyPress=true;
        switch (e.KeyCode)
        {
            case Keys.Escape:
            case Keys.F8: CloseSource(); break;
            case Keys.Tab:
                int count=pane.Book.Pages.Length;
                pane.Jump((pane.Page+(e.Shift?-1:1)+count)%count);
                break;
            case Keys.Up: pane.Scroll(-1); break;
            case Keys.Down: pane.Scroll(1); break;
            case Keys.PageUp: pane.Scroll(1-CodePane.Rows); break;
            case Keys.PageDown: pane.Scroll(CodePane.Rows-1); break;
            case Keys.Left: pane.Offset=Math.Max(0,pane.Offset-8); break;
            case Keys.Right:
                int width=pane.Current.Lines.Skip(pane.Top).Take(CodePane.Rows).Max(x=>x.Replace("\t","    ").Length);
                if (width>pane.Offset+80) pane.Offset+=8;
                break;
            case Keys.Home: pane.Jump(pane.Page); break;
        }
        Invalidate();
        return true;
    }

    void SourceClick(Point point)
    {
        var p=Local(point);
        if (p.X>=1278 && p.X<1370 && p.Y>=68 && p.Y<107) { CloseSource(); return; }
        if (sourcePane is not { } pane || p.X<69 || p.X>=344 || p.Y<164 || p.Y>=164+42*CodePane.Slots) return;
        int target=pane.First+(int)((p.Y-164)/42);
        if (target<pane.Book.Pages.Length) { pane.Jump(target); Invalidate(); }
    }

    void SourceWheel(MouseEventArgs e)
    {
        if (sourcePane is not { } pane) return;
        int rows=-3*Math.Sign(e.Delta);
        if (Local(e.Location).X<355) pane.List(rows);
        else pane.Scroll(rows);
        Invalidate();
    }

    FrameOverlay SourceCapture(Bitmap bmp,Graphics g,CodePane pane)
    {
        var book=pane.Book;
        var page=pane.Current;
        // The source is opt-in. The normal PNG, pick map and frame metadata
        // continue to describe the board and contain no source body.
        return new(bmp.Width,bmp.Height,path=>
        {
            bmp.Save(path,System.Drawing.Imaging.ImageFormat.Png);
            DrawSource(g);
            bmp.Save(Path.Combine(Path.GetDirectoryName(path)!,"source.png"),System.Drawing.Imaging.ImageFormat.Png);
        },SourceView:new { book.Id,book.Key,book.Workspace,book.Version,book.Active,
            page.Digest,page.Location,number=pane.Page+1,count=book.Pages.Length,
            firstLine=pane.Top+1,firstLink=pane.First+1,column=pane.Offset+1 });
    }

    void DrawSource(Graphics g)
    {
        if (sourcePane is not { } pane) return;
        var book=pane.Book;
        var page=pane.Current;
        var loc=page.Location;
        var state=g.Save();
        g.ResetTransform();
        using var shade=new SolidBrush(Color.FromArgb(190,3,13,22));
        g.FillRectangle(shade,ClientRectangle);
        g.TranslateTransform(ox,oy);
        g.ScaleTransform(scale,scale);
        g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        using var text=new Font("Segoe UI",14,GraphicsUnit.Pixel);
        using var strong=new Font("Segoe UI",16,FontStyle.Bold,GraphicsUnit.Pixel);
        using var title=new Font("Segoe UI",22,FontStyle.Bold,GraphicsUnit.Pixel);
        using var mono=new Font("Consolas",15,GraphicsUnit.Pixel);
        using var fmt=new StringFormat(StringFormat.GenericTypographic) {
            FormatFlags=StringFormatFlags.NoWrap,Trimming=StringTrimming.EllipsisCharacter,
            LineAlignment=StringAlignment.Center };
        void Fill(int x,int y,int w,int h,int color)
        {
            using var brush=new SolidBrush(Rgb(color));
            g.FillRectangle(brush,x,y,w,h);
        }
        void Label(string value,Font font,int x,int y,int w,int h,int color)
        {
            using var brush=new SolidBrush(Rgb(color));
            g.DrawString(value,font,brush,new RectangleF(x,y,w,h),fmt);
        }
        int mint=Design.Accent;
        Fill(54,52,1332,706,Deep);
        Fill(54,52,1332,66,Slate);
        Label($"{book.Key}   ·   #{book.Id}",title,78,56,580,55,Ink);
        Label($"{T("branch")}  {book.Branch}     /     {T("step")}  {book.Tick}",strong,664,56,380,55,Quiet);
        Label(book.Contract[..12],mono,1088,56,173,55,Quiet);
        Fill(1278,68,92,36,Line);
        Label("Esc    ×",strong,1296,68,73,36,Ink);
        Label(Russian?"Объявления":"Declarations",strong,78,123,172,34,mint);
        Label($"{pane.Page+1} / {book.Pages.Length}",text,261,123,86,34,Quiet);
        for (int i=0;i<CodePane.Slots && i+pane.First<book.Pages.Length;i++)
        {
            int index=i+pane.First;
            int y=164+i*42;
            var target=book.Pages[index].Location;
            if (pane.Page==index) { Fill(69,y,275,41,Line); Fill(69,y,3,41,mint); }
            Label(target.Symbol,strong,81,y,252,22,pane.Page==index?mint:Ink);
            Label(target.Kind+"  ·  "+Path.GetFileName(target.Path),text,81,y+19,250,20,Quiet);
        }
        Fill(355,118,1,597,Line);
        Label($"{loc.Path}:{loc.Line}  /  {loc.Symbol}",strong,378,123,660,34,Ink);
        string status=book.Workspace switch
        {
            "modified"=>Russian?"Файлы изменены  ·  показан снимок":"Files changed  ·  pinned source",
            "unavailable"=>Russian?"Каталог недоступен  ·  показан снимок":"Catalog unavailable  ·  pinned source",
            _ when loc.Status=="archived"=>Russian?"Исходники примера":"Bundled example source",
            _=>Russian?"Загруженная версия":"Loaded revision"
        };
        Label(status,text,1060,123,318,34,book.Workspace=="current"?mint:Sun);
        Fill(368,164,1002,CodePane.Rows*22,0x101F2A);
        for (int i=0;i<CodePane.Rows && i+pane.Top<page.Lines.Length;i++)
        {
            int number=pane.Top+i+1;
            int y=164+i*22;
            bool current=number==loc.Line;
            if (current) { Fill(368,y,1002,22,Line); Fill(368,y,3,22,mint); }
            string line=page.Lines[number-1].Replace("\t","    ");
            Label(number.ToString().PadLeft(5),mono,375,y,53,22,current?mint:Quiet);
            if (line.Length>pane.Offset)
                Label(line[pane.Offset..],mono,436,y,923,22,current?mint:
                    line.TrimStart().StartsWith("//",StringComparison.Ordinal) ? Quiet : Ink);
        }
        string help=Russian
            ? "Tab   Следующее объявление       ↑ ↓   Строки       ← →   Столбцы       Home   К объявлению       Esc   Вернуться"
            : "Tab   Next declaration       ↑ ↓   Lines       ← →   Columns       Home   Go to declaration       Esc   Return";
        Label(help,text,78,719,1286,33,Quiet);
        g.Restore(state);
    }
}
#endif
