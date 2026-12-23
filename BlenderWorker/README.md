# BlenderWorker

## Build

Requires the .NET 10 SDK or newer.

Build the worker and the local StreamlineBuilder from the repository root:

```bash
dotnet build BlenderWorker/BlenderWorker.csproj
dotnet build BoonOrg.StreamlineBuilder.csproj
```

On Windows, run the worker as follows:

```powershell
dotnet BlenderWorker\bin\Debug\net11.0\BlenderWorker.dll `
  --server 127.0.0.1 --port 48760 `
  --blender "C:\Program Files\Blender Foundation\Blender 5.3\blender.exe" `
  --builder "C:\path\to\BoonOrg.StreamlineBuilder.dll" `
  --builder-port 48750 --name worker-1
```

## macOS

If Blender was installed through the standard macOS installer, use the executable
inside the application bundle:

```text
/Applications/Blender.app/Contents/MacOS/Blender
```

From the repository root, build and start the worker as follows:

```bash
dotnet build BlenderWorker/BlenderWorker.csproj
dotnet build BoonOrg.StreamlineBuilder.csproj

dotnet BlenderWorker/bin/Debug/net11.0/BlenderWorker.dll \
  --server 127.0.0.1 --port 48760 \
  --blender "/Applications/Blender.app/Contents/MacOS/Blender" \
  --builder "$(pwd)/bin/Debug/net11.0/BoonOrg.StreamlineBuilder.dll" \
  --builder-port 48750 --name "$(hostname -s)"
```

Replace `127.0.0.1` with the IP address of the Blender work-distribution server.
The builder path above is the Debug build of the root project. If you built with
`dotnet build -c Release`, use `bin/Release/net11.0/BoonOrg.StreamlineBuilder.dll`
instead.

Verify the Blender executable from Terminal:

```bash
/Applications/Blender.app/Contents/MacOS/Blender --version
```

macOS may ask for permission to allow Blender or the worker to access local
folders; grant access for the folders used by the scenes and output.

The builder may instead be a published native executable. Install the Streamline Plugin in Blender;
the worker enables it if needed. Use this unencrypted protocol only on a trusted isolated network.
Cycles renders on all GPUs of the first supported backend found (OptiX, CUDA, HIP, oneAPI,
then Metal); the worker reports the selected devices. If no supported GPU is available,
the job fails rather than silently rendering on the CPU. Install the appropriate GPU
drivers and a Blender build with support for that backend on every worker.
The builder port defaults to 48750 and must be free. The worker starts its own builder,
keeps it for repeated batches of the same job, and requires their `.i` files to match.
Scene files may contain no streamline objects. Frames use Blender's supported range
1–1048574, with frame 1 at the coordinator's selected streamline start time
(zero by default). Later frames advance by 1/24 second; Blender's scene animation
still starts at frame 1. Update the worker to support a nonzero start time.
Temporary batch files are created in a
worker-owned directory under the system temporary directory and removed on normal exit.
Interrupted or failed jobs end the connection; restart the worker to reconnect.
For static geometry, set the scene's Streamline **Collection Name** before saving
the `.blend`, and install the collection-capable plugin on each worker. The worker
loads the collection before rendering and reports an error if loading fails.
The coordinator selects Full HD or 4K and 16-bit OpenEXR (HDR) or 8-bit PNG.
Update workers when using these settings; older workers support only 4K HDR.

After building, run the focused tests with Python 3:

```powershell
python -B -m unittest discover -s BlenderWorker\tests -v
```

On macOS or Linux:

```bash
python3 -B -m unittest discover -s BlenderWorker/tests -v
```
