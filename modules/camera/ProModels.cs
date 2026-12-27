// Optional runtime and model files are independently pinned. License notices
// and the source of each model are stored alongside the immutable downloads.
static class ProModels
{
    const string Source="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/a73b413935c22701e3b50626cd25fefa19e3c642/";
    static VisionModel Model(string file,int bytes,string hash,int edge,string input,string[] outputs,int[] sizes)
    {
        return new VisionModel(file,Source+file,bytes,hash,new long[]{1,3,edge,edge},input,outputs,sizes);
    }
    internal static readonly VisionModel Runtime=Model("stools-ort-1.24.4-x64.dll",17328152,
        "e7eedec6a6f26dc39dc948276a75ef6d2bee3fff944d874ceed0bbd3b97bff40",
        1,"",new[]{""},new[]{0});
}
