using System;
using System.Collections.Generic;

namespace DualPaneFinder
{
    public class DriveEntry
    {
        public string path { get; set; }
        public string label { get; set; }
        public string driveType { get; set; }
        public string freeSpace { get; set; }
    }

    public class MountedIsoEntry
    {
        public string letter { get; set; }
        public string drivePath { get; set; }
        public string isoPath { get; set; }
        public string fileName { get; set; }
    }

    public class QuickFolderEntry
    {
        public string key { get; set; }
        public string label { get; set; }
        public string subLabel { get; set; }
        public string path { get; set; }
        public string tooltip { get; set; }
        public bool available { get; set; }
    }

    public class NetworkPathEntry
    {
        public string alias { get; set; }
        public string path { get; set; }
    }

    public class FavoriteFolderEntry
    {
        public string name { get; set; }
        public string path { get; set; }
    }

    public class SynologyConnectionEntry
    {
        public string alias { get; set; }
        public string quickConnectId { get; set; }
        public string lastBaseUrl { get; set; }
        public string lastUser { get; set; }
    }

    public class BreadcrumbSegment
    {
        public string name { get; set; }
        public string path { get; set; }
    }

    public class FileEntry
    {
        public string id { get; set; }
        public string name { get; set; }
        public string path { get; set; }
        public string type { get; set; }
        public string ext { get; set; }
        public long sizeBytes { get; set; }
        public string date { get; set; }
        public bool hidden { get; set; }
        public bool isEmpty { get; set; }
        public string iconUrl { get; set; }
    }

    public class DirectoryListingResult
    {
        public string path { get; set; }
        public string root { get; set; }
        public List<BreadcrumbSegment> segments { get; set; }
        public string freeSpace { get; set; }
        public List<FileEntry> items { get; set; }

        public DirectoryListingResult()
        {
            segments = new List<BreadcrumbSegment>();
            items = new List<FileEntry>();
        }
    }

    public class OperationResult
    {
        public int processed { get; set; }
        public bool cancelled { get; set; }
        public string folderMode { get; set; }
        public List<string> errors { get; set; }
        public List<string> destinations { get; set; }

        public OperationResult()
        {
            errors = new List<string>();
            destinations = new List<string>();
        }
    }

    public class ProgressPayload
    {
        public string jobId { get; set; }
        public string operation { get; set; }
        public string detail { get; set; }
        public string speedText { get; set; }
        public int completed { get; set; }
        public int total { get; set; }
        public double percent { get; set; }
        public bool done { get; set; }
        public bool cancelled { get; set; }
    }

    public class SavedTabState
    {
        public string leftPath { get; set; }
        public string rightPath { get; set; }
        public string activePane { get; set; }
    }

    public class AppSettings
    {
        public string theme { get; set; }
        public string leftPath { get; set; }
        public string rightPath { get; set; }
        public string leftHomePath { get; set; }
        public string rightHomePath { get; set; }
        public int activeTabIndex { get; set; }
        public List<SavedTabState> tabs { get; set; }
        public List<NetworkPathEntry> networkPaths { get; set; }
        public List<SynologyConnectionEntry> synologyConnections { get; set; }
        public List<FavoriteFolderEntry> favoriteFolders { get; set; }
        public List<string> backupPaths { get; set; }
        public string backupFolderMode { get; set; }

        public AppSettings()
        {
            theme = "light";
            activeTabIndex = 0;
            tabs = new List<SavedTabState>();
            networkPaths = new List<NetworkPathEntry>();
            synologyConnections = new List<SynologyConnectionEntry>();
            favoriteFolders = new List<FavoriteFolderEntry>();
            backupPaths = new List<string>();
            backupFolderMode = "iso";
        }
    }
}
