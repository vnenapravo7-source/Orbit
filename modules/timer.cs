using System.Windows.Forms;

partial class Tool : Orbit
{
    protected override void StartModule()
    {
        FormBorderStyle=FormBorderStyle.None;
        ShowInTaskbar=false;
        Hotkey(Keys.T,()=>OpenFork('T'));
    }

    protected override void Open()
    {
        OpenFork('O');
    }

    protected override void CatalogAction(char action,int pid)
    {
        if(action=='T' || action=='C')OpenFork(action);
    }

    protected override void StopModule()
    {
        StopClassic();
    }
}
