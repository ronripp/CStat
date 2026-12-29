using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Services;
using Google.Apis.Upload;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace CStat.Data
{
    public class CSDropBox
    {
        private const string FolderMimeType = "application/vnd.google-apps.folder";
        private readonly bool _IsFullAccess;
        private readonly string _rootFolderId;
        private readonly FileExtensionContentTypeProvider _contentTypeProvider = new FileExtensionContentTypeProvider();

        public DriveService dbx { get; }
        public CSDropBoxFolderList FolderList { get; private set; } = new CSDropBoxFolderList();
        public bool _Allowed = true;

        public CSDropBox(IConfiguration configuration, bool isFullAccess = true)
        {
            Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            _IsFullAccess = isFullAccess;
            _rootFolderId = Configuration["CSGoogleDrive:RootFolderId"];
            if (string.IsNullOrWhiteSpace(_rootFolderId))
                throw new InvalidOperationException("Configure CSGoogleDrive:RootFolderId with the Drive folder ID used as the CStat document root.");

            var credential = GoogleCredential.GetApplicationDefault().CreateScoped(DriveService.Scope.Drive);
            dbx = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = Configuration["CSGoogleDrive:ApplicationName"] ?? "CStat"
            });
        }

        public IConfiguration Configuration { get; }

        public bool AllowFolderList(string folder)
        {
            if (_IsFullAccess)
                return true;

            return !new[] { "corporate", "camp events", "memorandums", "contacts", "mailings", "vault" }
                .Any(restricted => (folder ?? string.Empty).IndexOf(restricted, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public int GetFolderList(string folder)
        {
            if (!(_Allowed = AllowFolderList(folder)))
            {
                FolderList = new CSDropBoxFolderList();
                return 0;
            }

            FolderList = GetFolderList2(folder);
            return FolderList.Entries.Count;
        }

        public CSDropBoxFolderList GetFolderList2(string folder)
        {
            if (!(_Allowed = AllowFolderList(folder)))
                return new CSDropBoxFolderList();

            var folderId = ResolveFolderId(folder);
            var displayPath = GetDisplayPath(folder);
            var entries = ListChildren(folderId);
            return new CSDropBoxFolderList
            {
                Entries = entries.Select(item => ToEntry(item, CombinePath(displayPath, item.Name))).ToList()
            };
        }

        public string GetSharedLink(string path)
        {
            var file = GetFileByPath(path);
            return file.WebViewLink ?? string.Empty;
        }

        public async Task ListRootFolder()
        {
            var entries = await ListChildrenAsync(_rootFolderId);
            foreach (var item in entries.Where(item => item.MimeType == FolderMimeType))
                Console.WriteLine("D  {0}/", item.Name);

            foreach (var item in entries.Where(item => item.MimeType != FolderMimeType))
                Console.WriteLine("F{0,8} {1}", item.Size ?? 0, item.Name);
        }

        public async Task DownloadToFile(string folder, string file, string destPath)
        {
            var driveFile = GetFileByPath(CombinePath(folder, file));
            Google.Apis.Download.IDownloadProgress progress;
            using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                if (driveFile.MimeType != null && driveFile.MimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal))
                {
                    string exportMimeType = GetExportMimeType(driveFile.MimeType);
                    progress = await dbx.Files.Export(driveFile.Id, exportMimeType).DownloadAsync(output);
                }
                else
                {
                    progress = await dbx.Files.Get(driveFile.Id).DownloadAsync(output);
                }
            }

            if (progress.Status != Google.Apis.Download.DownloadStatus.Completed)
                throw new IOException("Google Drive did not complete the file download: " + progress.Exception?.Message);
        }

        public async Task UploadStringToFileAsync(string folder, string file, string content)
        {
            using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)))
            {
                await CreateOrUpdateFileAsync(ResolveFolderId(folder), file, GetContentType(file), stream);
            }
        }

        public async Task<CSDropBoxEntry> UploadFileAsync(string srcFile, string destFolder, string destFile)
        {
            using (var stream = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            {
                var driveFile = await CreateOrUpdateFileAsync(ResolveFolderId(destFolder), destFile, GetContentType(destFile), stream);
                return ToEntry(driveFile, CombinePath(destFolder, destFile));
            }
        }

        public bool UploadFile(string srcFile, string destFolder, string destFile)
        {
            var uploaded = UploadFileAsync(srcFile, destFolder, destFile).GetAwaiter().GetResult();
            return uploaded != null && uploaded.IsFile;
        }

        public bool FileExists(string path)
        {
            return FileExistsAsync(path).GetAwaiter().GetResult();
        }

        public async Task<bool> FileExistsAsync(string path)
        {
            var segments = GetPathSegments(path);
            if (segments.Length == 0)
                return false;

            try
            {
                var parentId = ResolveFolderId(string.Join("/", segments.Take(segments.Length - 1)));
                return FindByName(parentId, segments[segments.Length - 1]).Count > 0;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        private List<DriveFile> ListChildren(string folderId)
        {
            return ListChildrenAsync(folderId).GetAwaiter().GetResult();
        }

        private async Task<List<DriveFile>> ListChildrenAsync(string folderId)
        {
            var files = new List<DriveFile>();
            string pageToken = null;
            do
            {
                var request = dbx.Files.List();
                request.Q = "'" + EscapeQueryValue(folderId) + "' in parents and trashed = false";
                request.PageSize = 1000;
                request.PageToken = pageToken;
                request.Fields = "nextPageToken,files(id,name,mimeType,size,modifiedTime,webViewLink)";
                request.SupportsAllDrives = true;
                request.IncludeItemsFromAllDrives = true;
                var response = await request.ExecuteAsync();
                if (response.Files != null)
                    files.AddRange(response.Files);
                pageToken = response.NextPageToken;
            } while (!string.IsNullOrEmpty(pageToken));

            return files;
        }

        private List<DriveFile> FindByName(string parentId, string name)
        {
            var request = dbx.Files.List();
            request.Q = "'" + EscapeQueryValue(parentId) + "' in parents and name = '" + EscapeQueryValue(name) + "' and trashed = false";
            request.PageSize = 100;
            request.Fields = "files(id,name,mimeType,size,modifiedTime,webViewLink)";
            request.SupportsAllDrives = true;
            request.IncludeItemsFromAllDrives = true;
            var response = request.Execute();
            return response.Files?.ToList() ?? new List<DriveFile>();
        }

        private string ResolveFolderId(string path)
        {
            var parentId = _rootFolderId;
            foreach (var segment in GetPathSegments(path))
            {
                var folders = FindByName(parentId, segment)
                    .Where(item => item.MimeType == FolderMimeType)
                    .ToList();
                if (folders.Count == 0)
                    throw new FileNotFoundException("Google Drive folder was not found: " + path);
                if (folders.Count > 1)
                    throw new InvalidOperationException("Google Drive path is ambiguous because a folder name is duplicated: " + segment);
                parentId = folders[0].Id;
            }

            return parentId;
        }

        private DriveFile GetFileByPath(string path)
        {
            var segments = GetPathSegments(path);
            if (segments.Length == 0)
                throw new FileNotFoundException("A file path is required.");

            var parentId = ResolveFolderId(string.Join("/", segments.Take(segments.Length - 1)));
            var matches = FindByName(parentId, segments[segments.Length - 1]);
            if (matches.Count == 0)
                throw new FileNotFoundException("Google Drive file was not found: " + path);
            if (matches.Count > 1)
                throw new InvalidOperationException("Google Drive path is ambiguous because a file name is duplicated: " + path);
            return matches[0];
        }

        private async Task<DriveFile> CreateOrUpdateFileAsync(string parentId, string name, string contentType, Stream content)
        {
            var matches = FindByName(parentId, name);
            if (matches.Count > 1)
                throw new InvalidOperationException("Google Drive path is ambiguous because a file name is duplicated: " + name);

            var metadata = new DriveFile { Name = name };
            if (matches.Count == 1)
            {
                var update = dbx.Files.Update(metadata, matches[0].Id, content, contentType);
                update.SupportsAllDrives = true;
                update.Fields = "id,name,mimeType,size,modifiedTime,webViewLink";
                var progress = await update.UploadAsync();
                if (progress.Status != UploadStatus.Completed)
                    throw new IOException("Google Drive did not complete the file upload: " + progress.Exception?.Message);
                if (update.ResponseBody == null)
                    throw new IOException("Google Drive completed the upload without returning file metadata.");
                return update.ResponseBody;
            }

            metadata.Parents = new List<string> { parentId };
            var create = dbx.Files.Create(metadata, content, contentType);
            create.SupportsAllDrives = true;
            create.Fields = "id,name,mimeType,size,modifiedTime,webViewLink";
            var createProgress = await create.UploadAsync();
            if (createProgress.Status != UploadStatus.Completed)
                throw new IOException("Google Drive did not complete the file upload: " + createProgress.Exception?.Message);
            if (create.ResponseBody == null)
                throw new IOException("Google Drive completed the upload without returning file metadata.");
            return create.ResponseBody;
        }

        private CSDropBoxEntry ToEntry(DriveFile file, string path)
        {
            return new CSDropBoxEntry
            {
                Id = file.Id,
                Name = file.Name,
                MimeType = file.MimeType,
                PathDisplay = path,
                Size = file.Size ?? 0,
                ClientModified = file.ModifiedTimeDateTimeOffset?.DateTime ?? DateTime.MinValue,
                WebViewLink = file.WebViewLink
            };
        }

        private string GetContentType(string fileName)
        {
            return _contentTypeProvider.TryGetContentType(fileName, out var contentType)
                ? contentType
                : "application/octet-stream";
        }

        private static string GetExportMimeType(string mimeType)
        {
            switch (mimeType)
            {
                case "application/vnd.google-apps.document":
                    return "application/pdf";
                case "application/vnd.google-apps.spreadsheet":
                    return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                case "application/vnd.google-apps.presentation":
                    return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
                case "application/vnd.google-apps.drawing":
                    return "image/png";
                default:
                    return "application/pdf";
            }
        }

        private static string[] GetPathSegments(string path)
        {
            return (path ?? string.Empty).Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static string GetDisplayPath(string path)
        {
            return "/" + string.Join("/", GetPathSegments(path));
        }

        private static string CombinePath(string folder, string file)
        {
            return GetDisplayPath(string.Join("/", GetPathSegments(folder).Concat(GetPathSegments(file))));
        }

        private static string EscapeQueryValue(string value)
        {
            return (value ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'");
        }
    }

    public class CSDropBoxFolderList
    {
        public List<CSDropBoxEntry> Entries { get; set; } = new List<CSDropBoxEntry>();
    }

    public class CSDropBoxEntry
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string MimeType { get; set; }
        public string PathDisplay { get; set; }
        public long Size { get; set; }
        public DateTime ClientModified { get; set; }
        public string WebViewLink { get; set; }
        public bool IsFolder => MimeType == "application/vnd.google-apps.folder";
        public bool IsFile => !IsFolder;
    }
}

