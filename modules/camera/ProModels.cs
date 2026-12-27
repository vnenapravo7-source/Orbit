// Optional runtime and model files are independently pinned. License notices
// and the source of each model are stored alongside the immutable downloads.
static class ProModels
{
    const string Temporal="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/345b8945e07eb765d9095cba6fb05e052a24fe43/";
    internal static readonly VisionModel Dvd=new VisionModel("fastdvdnet-5-192.onnx",Temporal+"fastdvdnet-5-192.onnx",9930014,
        "1e48fe1deee1f9d0160aee4d3ed98db1d89866ee94c8d2d269de08e9e58c1f03",new long[]{1,16,192,192},"frames",new[]{"result"},new[]{3*192*192});
    const string Source="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/628c407e0cb42436f360cd5961b4ac0b29525342/";
    static VisionModel Model(string file,int bytes,string hash,int edge,string input,string[] outputs,int[] sizes)
    {
        return new VisionModel(file,Source+file,bytes,hash,new long[]{1,3,edge,edge},input,outputs,sizes);
    }
    internal static readonly VisionModel Runtime=Model("stools-ort-1.24.4-x64.dll",17328152,
        "e7eedec6a6f26dc39dc948276a75ef6d2bee3fff944d874ceed0bbd3b97bff40",
        1,"",new[]{""},new[]{0});
    internal static readonly VisionModel Fast=Model("espcn-fast-x2.onnx",36255,
        "e46115fa91d3d6496f66ec74c17201428a6b4f3c6edf4a1f795586a683ce8b55",
        160,"input",new[]{"output"},new[]{307200});
    internal static readonly VisionModel Quality=Model("espcn-quality-x2.onnx",195941,
        "bd067f96bbeb14d0447ee2e5194f0c482605026ef0f1d40d1dfd99f538ff8e0f",
        160,"input",new[]{"output"},new[]{307200});
}
