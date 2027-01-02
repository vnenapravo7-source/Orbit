using System;
using System.IO;
using System.Net;
using System.Drawing;
using System.Windows.Forms;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Collections.Generic;
using Row=System.Collections.Generic.Dictionary<string,object>;

partial class Tool : Orbit
{
    readonly TextBox token=new TextBox{UseSystemPasswordChar=true,Width=368,MaxLength=4096,
        AccessibleName="OAuth-токен Яндекса",Margin=new Padding(5,9,7,5)},
        search=new TextBox{Width=194,MaxLength=180,AccessibleName="Поиск",Margin=new Padding(3,10,5,4)};
    readonly MediaCheck remember=new MediaCheck("Сохранить вход в Windows",268),
        automatic=new MediaCheck("Обновлять раз в 30 с",230,true){Dock=DockStyle.Right};
    readonly MediaChoice houses=new MediaChoice("Выберите дом",193),
        rooms=new MediaChoice("Выберите комнату",192);
    readonly MediaPage cards=new MediaPage();
    readonly Label status=new Label{Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,
        ForeColor=MediaStyle.Sub,Padding=new Padding(4,0,4,0)};
    readonly MediaPage login=new MediaPage();
    readonly FlowLayoutPanel header=MediaStyle.Row(),nav=MediaStyle.Row();
    readonly MediaButton connect,update,logout;
    readonly MediaButton[] categories=new MediaButton[7];
    readonly NotifyIcon tray=new NotifyIcon{Text="sTools · Умный дом",Icon=SystemIcons.Application};
    readonly ContextMenuStrip quick=new ContextMenuStrip{Renderer=new MediaChoice.MenuPainter()};
    readonly ToolTip help=new ToolTip();
    readonly HashSet<string> favorites=new HashSet<string>(),hidden=new HashSet<string>();
    readonly string favoritesPath=Path.Combine(Root,"home-favorites.txt"),hiddenPath=Path.Combine(Root,"home-hidden.txt");
    string[] homeIds=new string[0],roomIds=new string[0];
    int page;
    HouseData data;
    Timer timer;
    bool confirming,building,stopping,resizing;
    string renderedCards;
    string Home {get{return houses.SelectedIndex>0 && houses.SelectedIndex<=homeIds.Length?
                             homeIds[houses.SelectedIndex-1]:"";}}
    string Room {get{return rooms.SelectedIndex>0 && rooms.SelectedIndex<=roomIds.Length?
                             roomIds[rooms.SelectedIndex-1]:"";}}
    public Tool()
    {
        Text="sTools · Умный дом";
        Size=new Size(738,500);MinimumSize=new Size(665,426);
        connect=new MediaButton("Подключить",133,()=>Send(null),true);
        update=new MediaButton("Обновить",110,()=>Send(null));
        logout=new MediaButton("Выйти",84,Logout);
        var client=new TextBox{AccessibleName="Client ID Яндекса",Width=368,MaxLength=64,Margin=new Padding(5,9,7,5)};
        var account=login.Body;
        account.Controls.AddRange(new Control[]{MediaStyle.Label("Подключение к Яндекс Умному дому",545,44),
            MediaStyle.Label("Создайте приложение для доступа к API Яндекса и выберите права iot:view и iot:control.",594,48),
            new MediaButton("Создать приложение",194,()=>OpenUrl("https://oauth.yandex.ru/client/new/")),
            new MediaButton("Инструкция",132,()=>OpenUrl("https://github.com/onegamerstory/Desktop-Yandex.Home-App#readme")),
            MediaStyle.Label("Укажите Client ID приложения и разрешите доступ в браузере.",584,42),
            new MediaInput(client),new MediaButton("Авторизация",140,delegate{
                string id=client.Text.Trim();
                if(id.Length<12 || id.Length>64 || !id.All(Uri.IsHexDigit))
                {Status("Укажите Client ID из кабинета Яндекс OAuth.");return;}
                OpenUrl("https://oauth.yandex.ru/authorize?response_type=token&client_id="+id);
            }),
            MediaStyle.Label("Вставьте полученный OAuth-токен",545,38),new MediaInput(token),connect,
            remember,MediaStyle.Label("Без сохранения токен действует до отключения модуля.",548,42)});
        foreach(int i in new[]{0,1,3,4,6,7,9,10}) account.SetFlowBreak(account.Controls[i],true);
        help.SetToolTip(remember,"Шифрование DPAPI для текущего пользователя Windows. «Выйти» удаляет локальное сохранение.");
        var textSearch=new MediaInput(search);
        var searchTitle=MediaStyle.Label("Поиск",55);
        header.AutoSize=false;header.WrapContents=false;header.Height=43;
        header.Controls.AddRange(new Control[]{houses,rooms,searchTitle,textSearch,update,logout});
        header.Resize+=delegate
        {
            int space=header.ClientSize.Width-header.Padding.Horizontal-searchTitle.Width-update.Width-logout.Width-
                header.Controls.Cast<Control>().Sum(c=>c.Margin.Horizontal)-4;
            if(space<160)return;
            houses.Width=Math.Max(98,(int)Math.Round(space*.300));
            rooms.Width=Math.Max(112,(int)Math.Round(space*.370));
            textSearch.Width=Math.Max(94,space-houses.Width-rooms.Width);
        };
        string[] labels={"Все","Избранное","Устройства","Группы","Сценарии","Датчики","Скрытые"};
        int[] widths={59,103,109,84,102,92,96};
        for(int i=0;i<categories.Length;i++)
        {
            int k=i;
            categories[i]=new MediaButton(labels[i],widths[i],()=>Filter(k));
            nav.Controls.Add(categories[i]);
        }
        nav.Padding=new Padding(1,3,1,7);
        var footer=new Panel{Dock=DockStyle.Bottom,Height=45,Padding=new Padding(2,5,2,6)};
        footer.Controls.AddRange(new Control[]{status,automatic});
        Controls.AddRange(new Control[]{cards,login,footer,nav,header});
        token.TextChanged+=delegate{if(!connected && !busy){stale=false;attempts=0;}};
        token.KeyDown+=(s,e)=>{ if(e.KeyCode==Keys.Enter) {e.SuppressKeyPress=true;Send(null);} };
        search.TextChanged+=delegate{if(!building)Filter(page);};
        houses.SelectedIndexChanged+=delegate{
            if(building)return;
            building=true;
            LoadRooms("");
            building=false;
            Filter(page);
        };
        rooms.SelectedIndexChanged+=delegate{if(!building)Filter(page);};
        cards.Body.Resize+=delegate{SizeCards();};
        cards.VisibleChanged+=delegate{if(cards.Visible)SizeCards();};
        tray.ContextMenuStrip=quick;
        quick.BackColor=MediaStyle.Field;quick.ForeColor=MediaStyle.Text;
        quick.ShowImageMargin=false;
        tray.MouseClick+=(s,e)=>{if(e.Button==MouseButtons.Left)quick.Show(Cursor.Position);};
        ReadFlags(favorites,favoritesPath);
        ReadFlags(hidden,hiddenPath);
        UpdateControls();
        Status("Для управления нужен ваш токен Яндекса.");
    }
    void OpenUrl(string address)
    {
        try {Process.Start(new ProcessStartInfo(address){UseShellExecute=true});}
        catch(Exception ex) {Status("Браузер недоступен. "+ex.Message);}
    }
    void Status(string text)
    {
        string line=text+(String.IsNullOrEmpty(connectionWarning)?"":" "+connectionWarning);
        MediaStyle.Status(status,line);
        help.SetToolTip(status,line);
    }
    protected override void StartModule()
    {
        ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
        StartQuickSnapshot();
        if(Environment.OSVersion.Platform==PlatformID.Win32NT && !HomeSnapshotPipe())Hotkey(Keys.H,ChooseScenario);
        timer=Every(1000,RefreshWhenDue);
        RestoreToken();
    }
    protected override void CatalogAction(char action,int pid)
    {
        if(action=='J') { RunFavorite(TakeHomeSelection()); return; }
        if(action=='K')
        {
            string input=TakeHomeToken();
            if(input!=null && !busy && !stopping && ValidToken(input.Substring(1)))
            {
                if(connected)Logout();
                remember.Checked=input[0]=='1';
                token.Text=input.Substring(1);
                Send(null);
            }
            return;
        }
        if(action=='Q' && connected && data!=null && !stopping) {
            if(HomeSnapshotPipe()){Send(null);return;}
            RefreshQuick();
            quick.Show(Cursor.Position);
        }
    }

    protected override void Open()
    {
        if(HomeSnapshotPipe())return;
        Reveal();
        if(!connected)token.Focus();
    }
    protected override void StopModule() {Shutdown();}
    void Shutdown()
    {
        if(stopping)return;
        stopping=true;
        if(timer!=null)timer.Dispose();
        AbortRequest();
        DisposeQuickSnapshot();
        token.Clear();
        tray.Visible=false;
        tray.Dispose();quick.Dispose();help.Dispose();
    }
    void Logout()
    {
        AbortRequest();
        connected=stale=false;attempts=0;
        RemoveSaved();
        token.Clear();remember.Checked=false;
        building=true;
        search.Clear();houses.Set(new string[0],0);rooms.Set(new string[0],0);
        building=false;
        page=0;data=null;
        tray.Visible=false;ClearQuick();ClearCards();
        UpdateControls();
        Status("Вы вышли. Данные устройств очищены.");
    }
    void ChooseScenario()
    {
        Reveal();
        if(connected){Filter(4);categories[4].Focus();}
        else token.Focus();
    }
    void UpdateControls()
    {
        login.Visible=!connected;header.Visible=nav.Visible=cards.Visible=automatic.Visible=connected;
        connect.Enabled=token.Enabled=remember.Enabled=update.Enabled=!busy;
        cards.Enabled=connected && !busy && !stale;
        tray.Visible=connected && data!=null && data.Items.Count>0;
        PublishQuickSnapshot();
        if(cards.Visible)SizeCards();
    }
    static string FavoriteKey(string key)
    {
        using(var sha=System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-","");
    }
    bool Favorite(Target target){return favorites.Contains(FavoriteKey(target.Key));}
    bool Hidden(Target target){return hidden.Contains(FavoriteKey(target.Key));}
    void ReadFlags(HashSet<string> flags,string path)
    {
        try
        {
            if(!File.Exists(path))return;
            var file=new FileInfo(path);
            if(file.Length>65536 || (file.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Проверьте "+file.Name);
            flags.UnionWith(File.ReadAllLines(path).Where(f=>f.Length==64 && f.All(Uri.IsHexDigit)).Select(f=>f.ToUpperInvariant()));
        }
        catch(Exception ex){connectionWarning="Не удалось загрузить настройки карточек. "+ex.Message;}
    }
    bool ToggleFlag(Target target,HashSet<string> flags,string path)
    {
        string key=FavoriteKey(target.Key);
        var next=new HashSet<string>(flags);
        if(!next.Remove(key))next.Add(key);
        if(next.Count*66>65536)throw new IOException("Слишком много сохранённых карточек.");
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllLines(tmp,next,new UTF8Encoding(false));
            if(File.Exists(path))
            {
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                    throw new InvalidDataException("Недопустимый путь к настройкам карточек.");
                File.Replace(tmp,path,null);
            }
            else File.Move(tmp,path);
        }
        finally {if(File.Exists(tmp))File.Delete(tmp);}
        flags.Clear();flags.UnionWith(next);
        RefreshQuick();
        PublishQuickSnapshot();
        return flags.Contains(key);
    }
    void ClearQuick()
    {
        while(quick.Items.Count>0)quick.Items[0].Dispose();
    }
    void RefreshQuick()
    {
        ClearQuick();
        if(data==null)return;
        foreach(var target in data.Items.Values.Where(t=>Favorite(t) && !Hidden(t)).OrderBy(t=>t.Title))
        {
            string title=target.Title+" · "+target.Status;
            var entry=new ToolStripMenuItem(title.Length>68?title.Substring(0,66)+"…":title)
                {ForeColor=MediaStyle.Text,ToolTipText=title};
            quick.Items.Add(entry);
            if(target.Scenario && Available(target.Data))
                QuickAction(entry,"Запустить сценарий",target,()=>Command.Scenario(target.Id));
            if(target.CanChange && Switch(target.Data)!=null)
            {
                bool? active=State(Switch(target.Data));
                if(active!=true)QuickAction(entry,"Включить",target,()=>Command.Action(target,Power,"on",true));
                if(active!=false)QuickAction(entry,"Выключить",target,()=>Command.Action(target,Power,"on",false));
            }
            if(entry.HasDropDownItems)
            {
                entry.DropDown.Renderer=quick.Renderer;
                entry.DropDownItems.Add("Подробнее",null,delegate{Reveal();ShowTarget(target);}).ForeColor=MediaStyle.Text;
            }
            else entry.Click+=delegate{Reveal();ShowTarget(target);};
        }
        if(quick.Items.Count>0)quick.Items.Add(new ToolStripSeparator());
        quick.Items.Add("Сценарии · "+HotkeyLabel(Keys.H),null,delegate{ChooseScenario();});
        quick.Items.Add("Открыть дом",null,delegate{Open();});
        quick.Items.Add("Обновить",null,delegate{Send(null);});
    }
    void QuickAction(ToolStripMenuItem entry,string label,Target target,Func<Command> command)
    {
        entry.DropDownItems.Add(label,null,delegate
        {
            if(!Current(target)){Reveal();Status("Обновите данные дома перед отправкой команды.");return;}
            try {Send(command(),true);}
            catch(Exception ex){Reveal();Status("Команда не отправлена. "+ex.GetBaseException().Message);}
        }).ForeColor=MediaStyle.Text;
    }
    void LoadRooms(string selected)
    {
        if(data==null)return;
        roomIds=data.Rooms.Where(pair=>Home.Length==0 || data.RoomHouse[pair.Key]==Home)
            .OrderBy(pair=>pair.Value).Select(pair=>pair.Key).ToArray();
        rooms.Set(new[]{"Все комнаты"}.Concat(roomIds.Select(key=>data.Rooms[key])),Array.IndexOf(roomIds,selected)+1);
    }
    void ShowData(HouseData model)
    {
        if(quick.Visible)quick.Close();
        string h=Home,r=Room;
        building=true;
        data=model;
        try
        {
            homeIds=data.Houses.OrderBy(pair=>pair.Value).Select(pair=>pair.Key).ToArray();
            houses.Set(new[]{"Все дома"}.Concat(homeIds.Select(id=>data.Houses[id])),Array.IndexOf(homeIds,h)+1);
            LoadRooms(r);
        }
        finally {building=false;}
        RefreshQuick();BuildCards(false);
    }
    bool Matches(Target target)
    {
        if((page==6)!=Hidden(target))return false;
        if(page==1 && !Favorite(target) || page==2 && (target.Group || target.Scenario) ||
           page==3 && !target.Group || page==4 && !target.Scenario || page==5 && !target.Sensor) return false;
        if(!target.InLocation(Home,Room))return false;
        string text=search.Text.Trim();
        return text.Length==0 || target.Matches(text);
    }
    void Filter(int next)
    {
        page=next;BuildCards(true);
    }
    void ClearCards()
    {
        var old=cards.Body.Controls.Cast<Control>().ToArray();
        cards.Body.Controls.Clear();
        foreach(var card in old){help.SetToolTip(card,null); card.Dispose();}
    }
    void SizeCards()
    {
        if(resizing || building || cards.Body.Width<100 || !cards.Visible)return;
        resizing=true;
        try
        {
            int w=cards.Body.ClientSize.Width-cards.Body.Padding.Horizontal-2;
            int cols=Math.Max(1,Math.Min(5,w/Math.Max(180,18*(int)Font.Size)));
            int pad=Math.Max(4,(int)Font.Size/3);
            cards.Body.SuspendLayout();
            foreach(Control item in cards.Body.Controls)
            {
                if(item is Tile)
                {
                    item.Margin=new Padding(pad);
                    item.Size=new Size(w/cols-pad*2,Math.Max(86,(int)Math.Round(Font.Size*7.2)));
                }
                else item.Width=Math.Max(30,w-12);
            }
            cards.Body.ResumeLayout(true);
        }
        finally {resizing=false;}
    }
    void BuildCards(bool reset)
    {
        if(data==null || building)return;
        var visible=data.Items.Values.Where(Matches).OrderByDescending(Favorite)
            .ThenBy(t=>t.Location).ThenBy(t=>t.Name).ToArray();
        string signature=page+"\n"+new JavaScriptSerializer().Serialize(visible.Select(item=>new[]{
            item.Key,item.Name,item.Location,item.Status,Favorite(item).ToString(),
            State(Switch(item.Data)).ToString()
        }).ToArray());
        if(!reset && signature==renderedCards)return;
        renderedCards=signature;
        building=true;
        cards.Body.SuspendLayout();
        try
        {
            ClearCards();
            for(int i=0;i<categories.Length;i++)categories[i].Highlighted=page==i;
            foreach(var item in visible)
            {
                var target=item;
                Action show=delegate { Target current;if(data!=null && data.Items.TryGetValue(target.Key,out current))ShowTarget(current); };
                Action<bool> set=on=> {
                    Target current;
                    if(data!=null && data.Items.TryGetValue(target.Key,out current) && Current(current))
                        Send(Command.Action(current,Power,"on",on));
                };
                var tile=new Tile(target,Favorite(target),show,set);
                help.SetToolTip(tile,target.Title+"\n"+target.Status);
                cards.Body.Controls.Add(tile);
            }
            if(cards.Body.Controls.Count==0)
                cards.Body.Controls.Add(MediaStyle.Label(page==1?"Выберите устройство или сценарий и нажмите «В избранное».":
                    page==6?"Здесь появятся карточки, которые вы скрыли. Нажмите «Вернуть», чтобы снова видеть их в доме.":"Ничего не найдено.",420,58));
        }
        finally
        {
            building=false;cards.Body.ResumeLayout(true);
            SizeCards();if(reset)cards.ShowStart();
        }
    }
    bool Current(Target target)
    {
        return connected && !stopping && !busy && !stale && !confirming && data!=null &&
            data.Items.ContainsKey(target.Key) && data.Items[target.Key]==target;
    }
    void ShowTarget(Target target)
    {
        if (stale) {Status("Сначала обновите данные дома.");return;}
        if(!Current(target))return;
        confirming=true;
        int epoch=session;
        try
        {
            using(var form=new Details(target,Favorite(target),()=>ToggleFlag(target,favorites,favoritesPath),
                Hidden(target),()=>ToggleFlag(target,hidden,hiddenPath)))
            {
                var result=form.ShowDialog(this);
                if(epoch!=session || stopping)return;
                BuildCards(false);
                if(result==DialogResult.OK && form.Result!=null) Send(form.Result);
            }
        }
        catch(Exception ex){Status("Проверьте параметры устройства. "+ex.GetBaseException().Message);}
        finally {confirming=false;PublishQuickSnapshot();}
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)Shutdown();
        base.Dispose(disposing);
    }
#if HOME_TEST
    public static void Main()
    {
        CheckHome();
        var serializer = new JavaScriptSerializer();
        var data = serializer.Deserialize<Row>(@"{""status"":""ok"",""devices"":[{""id"":""lamp"",""capabilities"":[{""type"":""devices.capabilities.on_off"",""state"":{""instance"":""on"",""value"":false,""action_result"":{""status"":""DONE""}}}]}]}");
        var cap = Switch(Rows(data, "devices").Single());
        if (!Done(data, "lamp") || Done(data, "other") || State(cap) != false || State(null) != null)
            throw new Exception("Invalid response handling");
        Nested(Nested(cap, "state"), "action_result")["status"] = "ERROR";
        if (Done(data, "lamp") || Available(new Row { { "is_active", false } })) throw new Exception("Unsafe action state");
        bool revoked;
        string error = ErrorMessage(new WebException("private", WebExceptionStatus.Timeout), out revoked);
        if (revoked || error.Contains("private")) throw new Exception("Unexpected network error");
        var device = serializer.Deserialize<Row>(@"{""capabilities"":[{""type"":""devices.capabilities.range"",""parameters"":{""instance"":""brightness"",""range"":{""min"":1,""max"":100}}},{""type"":""devices.capabilities.mode"",""parameters"":{""instance"":""thermostat"",""modes"":[{""value"":""cool""}]}},{""type"":""devices.capabilities.range"",""parameters"":{""instance"":""unsupported""}}]}");
        var settings = AvailableSettings(device).ToArray();
        if (settings.Length != 2 || settings[0].Min != 1 || settings[1].Choices.Single() != "cool")
            throw new Exception("Unavailable capabilities exposed");
        if (Done(data, "group", Power, "on", true)) throw new Exception("Partial failure ignored");
        var sample=serializer.Deserialize<Row>(@"{""status"":""ok"",
            ""households"":[{""id"":""h1"",""name"":""Дом""}],
            ""rooms"":[{""id"":""r1"",""name"":""Кухня"",""household_id"":""h1"",""devices"":[""lamp""]}],
            ""devices"":[
                {""id"":""lamp"",""name"":""Свет"",""capabilities"":[
                    {""type"":""devices.capabilities.on_off"",""state"":{""instance"":""on"",""value"":false}},
                    {""type"":""devices.capabilities.color_setting"",""parameters"":{""color_model"":""rgb"",""temperature_k"":{""min"":2700,""max"":4100}}}]},
                {""id"":""lamp2"",""name"":""Лампа 2"",""capabilities"":[
                    {""type"":""devices.capabilities.on_off"",""state"":{""instance"":""on"",""value"":true}}]},
                {""id"":""sensor"",""properties"":[{""parameters"":{""unit"":""unit.percent""},""state"":{""instance"":""humidity"",""value"":63}}]},
                {""id"":""ac"",""capabilities"":[{""type"":""devices.capabilities.range"",""parameters"":{""instance"":""temperature"",
                    ""range"":{""min"":16,""max"":30,""precision"":0.5}}}]}
            ],
            ""groups"":[{""id"":""lights"",""devices"":[""lamp"",""lamp2""]},{""id"":""mix"",""devices"":[""lamp"",""sensor""]}],
            ""scenarios"":[{""id"":""morning""},{""id"":""../bad""}]}");
        var house=new HouseData(sample);
        if(house.Items.Count!=7 || house.Items["devices/lamp"].Title!="Дом · Кухня · Свет" ||
           house.Items["devices/sensor"].Status!="Влажность · 63 %" ||
           AvailableSettings(house.Items["devices/ac"].Data).Single().Step!=.5m ||
           !AvailableSettings(house.Items["devices/lamp"].Data).Select(s=>s.Instance).SequenceEqual(new[]{"rgb","temperature_k"}))
            throw new Exception("Invalid device display data");
        var lights=house.Items["groups/lights"];
        if(Switch(lights.Data)==null || State(Switch(lights.Data))!=null || Switch(house.Items["groups/mix"].Data)!=null)
            throw new Exception("Unsupported group power");
        var command=Command.Action(lights,Power,"on",true);
        var body=serializer.Deserialize<Row>(command.Body);
        if(command.Path!="devices/actions" || Rows(body,"devices").Count()!=2 ||
            !Rows(body,"devices").All(row=>State(Rows(row,"actions").Single())==true))
            throw new Exception("Bad group request");
        var partial=serializer.Deserialize<Row>(@"{""status"":""ok"",""devices"":[{""id"":""lamp"",""capabilities"":[{""type"":""devices.capabilities.on_off"",""state"":{""instance"":""on"",""action_result"":{""status"":""DONE""}}}]}]}");
        if(Confirmed(partial,command))throw new Exception("One confirmation for two commands");
        var lamp=Rows(partial,"devices").Single();
        partial["devices"]=new[]{lamp,new Row(lamp){{"other",false}}};
        Rows(partial,"devices").Last()["id"]="lamp2";
        if(!Confirmed(partial,command) || Command.Scenario("morning").Path!="scenarios/morning/actions")
            throw new Exception("Confirmation error");
        if(!ValidToken("example.fake-local_token") || ValidToken("a\nb") || ValidToken("a b") ||
           ValidToken("abc\r\nHeader:a") || FavoriteKey("x").Length!=64 ||
           FromHsv(120,100,100).ToArgb()!=Color.Lime.ToArgb() || FromHsv(240,100,100).ToArgb()!=Color.Blue.ToArgb())
            throw new Exception("Invalid input accepted");
        using(var app=new Tool())
        {
            app.data=house;
            app.connected=true;
            string lampKey=FavoriteKey("devices/lamp"), groupKey=FavoriteKey("groups/lights"), sceneKey=FavoriteKey("scenarios/morning");
            app.favorites.Clear();app.hidden.Clear();
            app.favorites.UnionWith(new[]{lampKey,groupKey,sceneKey,FavoriteKey("devices/sensor")});
            var cards=app.CardFavorites().ToArray();
            var lampCard=cards.Single(row=>row.id==lampKey);
            var groupCard=cards.Single(row=>row.id==groupKey);
            var sceneCard=cards.Single(row=>row.id==sceneKey);
            var snapshot=serializer.DeserializeObject(serializer.Serialize(cards)) as object[];
            if(snapshot==null || snapshot.Length!=cards.Length ||
               !snapshot.Cast<Row>().All(row=>row.ContainsKey("title") && row.ContainsKey("mode") && !row.ContainsKey("Target")))
                throw new Exception("Unexpected favorites card payload");
            if(cards.Length!=3 || lampCard.mode!=0 || groupCard.mode!=3 || sceneCard.mode!=2 ||
               BuildFavoriteCommand(lampCard,'0')!=null || BuildFavoriteCommand(lampCard,'1').Path!="devices/actions" ||
               BuildFavoriteCommand(groupCard,'0').Path!="devices/actions" ||
               BuildFavoriteCommand(sceneCard,'S').Path!="scenarios/morning/actions" || BuildFavoriteCommand(sceneCard,'1')!=null)
                throw new Exception("Unexpected favorites card action");
            app.hidden.Add(lampKey);
            app.stale=true;
            if(app.CardFavorites().Any(row=>row.id==lampKey || row.ready))throw new Exception("Hidden or stale commands were exposed");
            app.data=new HouseData(HomeFixture());
            app.stale=false;
            app.favorites.Clear();app.favorites.Add(FavoriteKey("devices/off"));
            if(app.CardFavorites().Single().ready)throw new Exception("An offline favorite accepted a command");
            using(var pipe=new MemoryStream(Encoding.ASCII.GetBytes("1"+lampKey+"\n")))
                if(ReadHomeSelection(pipe)!="1"+lampKey)throw new Exception("Private home command did not round-trip");
            using(var pipe=new MemoryStream(Encoding.ASCII.GetBytes("1"+new string('x',64)+"\n")))
                if(ReadHomeSelection(pipe)!=null)throw new Exception("Invalid favorite ID accepted");
        }
        Console.WriteLine("Home response, household, sensor, group and command tests passed");
    }
#endif
}
