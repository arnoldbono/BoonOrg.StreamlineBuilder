# BlenderWorker

Build with `dotnet build BlenderWorker\BlenderWorker.csproj`. Example:

```powershell
dotnet BlenderWorker\bin\Debug\net10.0\BlenderWorker.dll `
  --server 127.0.0.1 --port 48760 `
  --blender "C:\Program Files\Blender Foundation\Blender 5.3\blender.exe" `
  --builder "C:\path\to\BoonOrg.StreamlineBuilder.dll" `
  --builder-port 48750 --name worker-1
```

The builder may instead be a published native executable. Install the Streamline Plugin in Blender;
the worker enables it if needed. Use this unencrypted protocol only on a trusted isolated network.
The builder port defaults to 48750 and must be free. The worker starts its own builder,
keeps it for repeated batches of the same job, and requires their `.i` files to match.
Scene files may contain no streamline objects. Frames use Blender's supported range
1–1048574, with frame 1 at time zero. Temporary batch files are created in a
worker-owned directory under the system temporary directory and removed on normal exit.
Interrupted or failed jobs end the connection; restart the worker to reconnect.

After building, run the focused tests with Python 3:

```powershell
python -B -m unittest discover -s BlenderWorker\tests -v
```
