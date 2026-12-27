using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.Intrinsics.X86;
using System.Text;


namespace Bitcask.Core
{
    public class BitcaskStore
    {
        public readonly struct RecordMetadata
        {
            public readonly int FileId;
            public readonly long ValuePosition;
            public readonly int ValueSize;
            public readonly long Timestamp;           
            public RecordMetadata(int fileId, long valuePosition, int valueSize, long timestamp)
            {
                FileId = fileId;
                ValuePosition = valuePosition;
                ValueSize = valueSize;
                Timestamp = timestamp;
            }
        }
        private string _activePath;
        private string _mergeFilePath;
        private string _hintPath;
        private readonly string _dbPath;
        private readonly int _maxFileSize;
        private int _nextFileId;
        private const int _tombstone = -1;
        private const int _headerSize = 4 + 8 + 4 + 4; // CRC32 (4 bytes) + Timestamp (8 bytes) + Key Size (4 bytes) + Value Size (4 bytes)
        private const int _maxFileLimit = 4;
        private const int _deadLimit = 4;
        Dictionary<string, RecordMetadata> _index = new Dictionary<string, RecordMetadata>();
        public BitcaskStore(string dbPath, int maxFileSize =60)
        {
            _maxFileSize=maxFileSize;
            _dbPath= dbPath;
            Directory.CreateDirectory(dbPath);
            List<string> files = Directory.GetFiles(dbPath, "cask.*")
                      .OrderBy(f => ExtractFileId(f)).ToList();
            string metadataPath  = Path.Combine(dbPath, "metadata.txt");
            string metadataValue = File.Exists(metadataPath) ? File.ReadAllText(metadataPath).Trim() : null;
            //for segmentation
            _nextFileId = files.Count == 0?1:files.Max(f =>ExtractFileId(f)+1);

            foreach (string file in files)
            {               
                var fi = new FileInfo(file);
                int fileId = ExtractFileId(file);
                 _hintPath = Path.Combine(dbPath, $"hint{fileId}");
                if (fi.Exists && fi.Length > 0 && !File.Exists(_hintPath))
                {
                    using (var stream = System.IO.File.OpenRead(file))
                    using (var reader = new BinaryReader(stream))
                    {
                        while (stream.Position < stream.Length)
                        {
                            long recordStart = stream.Position;
                            //what if write is broken midway? we need to check if we have enough bytes to read the header, if not break the loop and ignore this record
                            if (stream.Length - stream.Position < _headerSize)
                            {                
                                break;
                            }
                            byte[] storedCrc = reader.ReadBytes(4);
                            long timeStamp = reader.ReadInt64();
                            int keySize = reader.ReadInt32();
                            int valSize =  reader.ReadInt32();                      
                            byte[] keyBytes = reader.ReadBytes(keySize);
                            //in case file values are corrupted and we have negative key size or value size, we should break the loop and ignore this record
                            if (keySize<0 || valSize < _tombstone)
                            {
                                break;
                            }
                            long valPosition = stream.Position; 
                            string key = Encoding.UTF8.GetString(keyBytes);
                            long valueLen = valSize == _tombstone ? 0 : valSize;
                            // does whole record fit in the file? if not, break the loop and ignore this record
                            if (recordStart + _headerSize + keySize + valueLen > stream.Length)
                                break;
                            if (valSize == _tombstone)
                            {
                                byte[] payloadDel = BitConverter.GetBytes(timeStamp)
                                .Concat(BitConverter.GetBytes(keySize))                               
                                .Concat(BitConverter.GetBytes(valSize))
                                .Concat(keyBytes)
                                .ToArray();
                                byte[] computedCrcDel = System.IO.Hashing.Crc32.Hash(payloadDel);
                                if (storedCrc.SequenceEqual(computedCrcDel))
                                {
                                    _index.Remove(key);
                                }
                                continue;

                            }
                            else
                            {
                                byte[] valueBytes = reader.ReadBytes(valSize);
                                byte[] payload = BitConverter.GetBytes(timeStamp)
                                    .Concat(BitConverter.GetBytes(keySize))
                                    .Concat(BitConverter.GetBytes(valSize))
                                    .Concat(keyBytes)
                                    .Concat(valueBytes).ToArray();

                                byte[] computedCrc = System.IO.Hashing.Crc32.Hash(payload);
                                if (!storedCrc.SequenceEqual(computedCrc))
                                {
                                    continue;
                                }
                                var recordMetaData = new RecordMetadata(fileId, valPosition, valSize, timeStamp);

                                _index[key] = recordMetaData;
                            }
                        }
                    }

                }
                else if (fi.Exists && fi.Length > 0 && File.Exists(_hintPath))
                {
                    // hint file = timestamp, key size, value size, value position and key
                    // dict = key -> RecordMetadata(fileId, valuePosition, valueSize, timestamp)
                    int hintFileId = fileId;
                    using (var stream = System.IO.File.OpenRead(_hintPath))
                    using (var reader = new BinaryReader(stream))
                    {
                        while (stream.Position < stream.Length)
                        {
                            long timestamp = reader.ReadInt64();
                            int keySize = reader.ReadInt32();
                            int valueSize = reader.ReadInt32();
                            long valuePosition = reader.ReadInt64();
                            byte[] keyBytes = reader.ReadBytes(keySize);
                            string key = Encoding.UTF8.GetString(keyBytes);
                            var recordMetaData = new RecordMetadata(hintFileId, valuePosition, valueSize, timestamp);
                            _index[key] = recordMetaData;
                        }
                    }


                }
            }
            if (files.Count == 0)
            {
                _activePath = Path.Combine(dbPath, "cask.0");
                _nextFileId = 1;
            }
            else
            {
                _activePath = metadataValue!=null ? Path.Combine(dbPath, $"cask.{metadataValue}") : files.Last(); 
            }
        }


        private int ExtractFileId(string path)
        {
            string fileName = Path.GetFileName(path);
            return int.Parse(fileName.Split('.')[1]); 
        }

        public void Set(string key,string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            ArgumentNullException.ThrowIfNull(key);
            Byte[] record = Encode(key, value, out long timestamp, out int valueOffsetInRecord, false);       
            long recordStart = Append(record); 
            _index[key] = new RecordMetadata(ExtractFileId(_activePath),recordStart + valueOffsetInRecord,record.Length-valueOffsetInRecord,timestamp);
        }
        private byte[] Encode(string key, string value, out long timestamp, out int valueOffsetInRecord, bool _isDeleted)
        {
            //Timestamp,Key Size, Value Size,Key,Value

            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            byte[] timestampBytes = BitConverter.GetBytes(timestamp);
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            byte[] keySizeByte = BitConverter.GetBytes(keyBytes.Length);
            byte[] valueBytes = _isDeleted ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(value);
            valueOffsetInRecord = _headerSize + keyBytes.Length;
            byte[] valueSizeByte = BitConverter.GetBytes(_isDeleted ? _tombstone : valueBytes.Length);
            byte[] payload;
            payload = timestampBytes
                                 .Concat(keySizeByte)
                                .Concat(valueSizeByte)
                                .Concat(keyBytes)
                                .Concat(valueBytes)
                                .ToArray();

            byte[] crcBytes = System.IO.Hashing.Crc32.Hash(payload);

            byte[] record = crcBytes.Concat(payload).ToArray();

            return record;
        }

        public long Append(byte[] record)
        {
            EnsureActiveFileHasRoom();
            using var fs = new FileStream(_activePath, FileMode.Append);
            long start = fs.Length;
            fs.Write(record);
            return start;
        }

        private void EnsureActiveFileHasRoom()
        {
            var fileInfo = new FileInfo(_activePath);
            if (fileInfo.Exists && fileInfo.Length > _maxFileSize)
            {
                _activePath = Path.Combine(_dbPath, $"cask.{_nextFileId}");
                string metadataPath = Path.Combine(_dbPath, "metadata.txt");
                File.WriteAllText(metadataPath, _nextFileId.ToString());
                _nextFileId++;
            }            
        }
        public string Get(string key)
        {
            if (!_index.TryGetValue(key, out var metaData))
                return null;           
            int fileId = metaData.FileId;
            string fileName = getFilePath(fileId);
            string fileDirectory  = combinePath(_dbPath, fileName);
            var fi = new FileInfo(fileDirectory);
            string strValue = "";
            if (fi.Exists && fi.Length > 0)
            {
                using var fs = new FileStream(fileDirectory, FileMode.Open, FileAccess.Read);
                using var br = new BinaryReader(fs);
                fs.Seek(metaData.ValuePosition, SeekOrigin.Begin);
                byte[] byteValue = br.ReadBytes(metaData.ValueSize);
                strValue = Encoding.UTF8.GetString(byteValue);
            }
            return strValue == "" ? null : strValue;
        }   
        public void Delete(string key)
        {
            if (!_index.ContainsKey(key))
                return;

            Append(Encode(key,null, out long timestamp, out _, true));           
            //var fileInfo = new FileInfo(_activePath);
            _index.Remove(key);

        }
        public void Merge()
        {
            CreateMetaFile();
            //1-find the non active files
            List<int> inactiveFileIds = GetInactiveFileIds();         
            //find dead records ratio
            if (ShouldMerge(inactiveFileIds) && inactiveFileIds.Count > _maxFileLimit)
            {
                MergeFiles(inactiveFileIds);
            }   
            DeleteInactiveFiles(inactiveFileIds);
        }

        private void DeleteInactiveFiles(List<int> inactiveFileIds)
        {
            //Delete inactive files i.e Inactive files + old merged files + their corresponding hint files
            foreach (int inactiveFileId in inactiveFileIds)
            {
                string inactiveFilePath = getFilePath(inactiveFileId);
                string hintFilePath = Path.Combine(_dbPath, $"hint{inactiveFileId}");
                if (File.Exists(inactiveFilePath))
                {
                    File.Delete(inactiveFilePath);
                }
                if (File.Exists(hintFilePath))
                {
                    File.Delete(hintFilePath);
                }
            }
        }
        private void CreateMetaFile()
        {
            if(!File.Exists(Path.Combine(_dbPath, "metadata.txt")))
            {
                File.WriteAllText(Path.Combine(_dbPath, "metadata.txt"), ExtractFileId(_activePath).ToString());
            }
        }

        private void MergeFiles(List<int> inactiveFileIds)
        {
            /* merge:
            Step 1: Match the records in the index with the records in the inactive files.
            step 2 : If a common file is found, read the record from the inactive file and write it to the new hint file
            step 3: hint record should contain the timestamp, key size, value size, value position and key
            //            
             */
            string directory = Path.GetDirectoryName(Path.GetFullPath(_dbPath));
             _hintPath = Path.Combine(directory, $"hint{ExtractFileId(_activePath)}");
            _mergeFilePath = Path.Combine(_dbPath, $"cask.{_nextFileId}");
            using var stream = new FileStream(_hintPath, FileMode.Append, FileAccess.Write);
            using var writer = new BinaryWriter(stream);
            foreach (var kvp in _index)
            {
                if(inactiveFileIds.Contains(kvp.Value.FileId))
                {
                    string key = kvp.Key;
                    string value = Get(key);
                    var timestamp = kvp.Value.Timestamp;
                    var position = kvp.Value.ValuePosition;
                    byte[] record = Encode(key, value, out long ts, out int valueOffsetInRecord, false);
                    AppendToNewMergedFile(record);
                    WriteHintData(writer,key,value,timestamp,position);                                    
                }
            }
        }
        private void AppendToNewMergedFile(byte[] record)
        {
            EnsureMergeFileHasRoom();
            using var fs = new FileStream(_mergeFilePath, FileMode.Append, FileAccess.Write);
            fs.Write(record);
        }

        private void EnsureMergeFileHasRoom()
        {
            var fileInfo = new FileInfo(_mergeFilePath);
            if (fileInfo.Exists && fileInfo.Length > _maxFileSize)
            {
                _mergeFilePath = Path.Combine(_dbPath, $"cask.{++_nextFileId}");
                _hintPath = Path.Combine(_dbPath, $"hint{_nextFileId}");
            }
        }

        //timestamp, key size, value size, value position and key
        private void WriteHintData(BinaryWriter writer,string key, string value,long timestamp, long valueOffsetInRecord)
        {
            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            writer.Write(timestamp);
            writer.Write(keyBytes.Length);
            writer.Write(Encoding.UTF8.GetByteCount(value)); 
            writer.Write(valueOffsetInRecord);
            writer.Write(keyBytes);          
        }
        private bool ShouldMerge(List<int> inactiveFileIds)
        {
            //dead records = tombstone + overwritten
            //RecordMetadata(int fileId, long valuePosition, int valueSize, long timestamp)
            //if latest records are in dict, then we can check via file id
            /*i am considering total live records/total no of records for now, ill change it later if needed
            Case 1 - all records in dict dont point to a file->consider the whole file size
Case2 - they do point->liveRecord + = record.size, deadRecords = filesize - liveRecord
do this for all the files ?*/
            //make one pass over dict, add live bytes per file id, compare against file size
            long totalRecords = 0;
            long liveRecords = 0;
            var live = ComputeLiveBytes();
            foreach(int id in inactiveFileIds)
            {
               long fileSize = new FileInfo(Path.Combine(_dbPath, $"Cask.{id}")).Length;
                if (fileSize == 0) continue;
                long deadBytes = fileSize - live.GetValueOrDefault(id);
                if((double)deadBytes / fileSize > _deadLimit)
                {
                    return true;
                }
            }
            return false;          
        }
        private Dictionary<int,long> ComputeLiveBytes()
        {
            var live = new Dictionary<int, long>();
            foreach(var kvp in _index)
            {
                int fileId = kvp.Value.FileId;
                int valueSize = kvp.Value.ValueSize;
                if (live.ContainsKey(fileId))
                {
                    live[fileId] += _headerSize+ Encoding.UTF8.GetByteCount(kvp.Key)+ valueSize;
                }
                else
                {
                    live[fileId] = _headerSize + Encoding.UTF8.GetByteCount(kvp.Key) + valueSize;
                }
            }
            return live;
        }

        private List<int> GetInactiveFileIds()
        {
            int activeFileId = ExtractFileId(_activePath);
            return Directory.GetFiles(_dbPath, "cask.*").
                Select(ExtractFileId).Where(id => id != activeFileId).
                OrderBy(id => id)
                .ToList();
        }
        
        private string getFilePath(int fileId) => Path.Combine(_dbPath, $"cask.{fileId}");
        private string combinePath(string dbPath, string fileName) => Path.Combine(dbPath, fileName);
    }
}
