// Optional runtime and model files are independently pinned. License notices
// and the source of each model are stored alongside the immutable downloads.
static class ProModels
{
    const string Temporal="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/345b8945e07eb765d9095cba6fb05e052a24fe43/";
    internal static readonly VisionModel Dvd=new VisionModel("fastdvdnet-5-192.onnx",Temporal+"fastdvdnet-5-192.onnx",9930014,
        "1e48fe1deee1f9d0160aee4d3ed98db1d89866ee94c8d2d269de08e9e58c1f03",new long[]{1,16,192,192},"frames",new[]{"result"},new[]{3*192*192});
    internal static readonly VisionModel RealVideo=new VisionModel("realbasicvsr-3-128.onnx",Temporal+"realbasicvsr-3-128.onnx",33672523,
        "c7290f8324e262985697dd0e866471c9dca6b669fe5dcecb1ef1b3f11172d46a",new long[]{1,9,128,128},"frames",new[]{"result"},new[]{3*512*512});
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
    internal static readonly VisionModel Mesh=Model("face_landmarks.onnx",4864717,
        "111795f8703cdeb6d0c68a9f3cc966a0f23f8786bb00f4577a11f461fc4276ac",
        256,"input",new[]{"landmarks","score"},new[]{1434,1});
    internal static readonly VisionModel Iris=Model("iris_landmarks.onnx",2683089,
        "e3c8ae73a21415e396688d655d5f1d9e1cb5a01b7ed19962de76c06458bfddcb",
        64,"input_1",new[]{"output_eyes_contours_and_brows","output_iris"},new[]{213,15});
    internal static readonly VisionModel Skin=Model("skin_segmenter.onnx",16453469,
        "e5538d87d7de2308b04c55c8927ba7f2e471d9e88975d93a7298252e87eead6e",
        256,"image",new[]{"classes"},new[]{393216});
    internal static readonly VisionModel Quick=Model("skin384.onnx",53565256,
        "0efba47f47c31c932f823cbe8fe0f7c3c945cb042367a473e0f51e8cd272b1e2",
        384,"image",new[]{"blend"},new[]{442368});
    internal static readonly VisionModel Fine=Model("skin512.onnx",53565389,
        "989510659aba7d65ce0810ad883166e0e38ad640bcc5cf2919a1f644bfd2baa1",
        512,"image",new[]{"blend"},new[]{786432});
}
