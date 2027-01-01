namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<int> ImagesAsync(CancellationToken token)
    {
        switch (_args.Action)
        {
            case "" or "list":
                var images = _host.Images.List(_args.Number("limit") ?? 512);
                return Print(images, string.Join('\n', images));
            case "export":
                string id = _args.Require(2, "Use images export ID FILE.png.");
                if (_args.At(4) != null || _args.Has("output") && _args.At(3) != null)
                    throw new ArgumentException("Supply only one destination.");
                string file = Path.GetFullPath(_args.Get("output") ?? _args.Require(3, "Use images export ID FILE.png."));
                if (!Path.GetExtension(file).Equals(".png", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose a new .png file.");
                var image = _host.Images.Read(id);
                await SavePrivateAsync(file, Convert.FromBase64String(image.DataBase64), false, token);
                return Print(new { id, file, image.MediaType }, file);
            case "delete":
                string target = _args.Require(2, "Use images delete ID.");
                if (_args.At(3) != null) throw new ArgumentException("Delete one image at a time.");
                if (!await ConfirmAsync($"Delete {target} from this profile?", token)) return 0;
                token.ThrowIfCancellationRequested();
                if (!_host.Images.Delete(target))
                    throw new FileNotFoundException("The generated image was not found.");
                return Print(new { deleted = target }, "Deleted " + target);
            default:
                throw new ArgumentException("Use images list, export ID FILE.png or delete ID.");
        }
    }
}
